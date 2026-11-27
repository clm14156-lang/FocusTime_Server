#!/usr/bin/env python3
"""Update the existing FocusTime Docker rehearsal on Ubuntu using one command."""

import argparse
import copy
import ipaddress
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import time


def run(args, capture=True):
    result = subprocess.run(args, text=True, stdout=subprocess.PIPE if capture else None,
                            stderr=subprocess.PIPE if capture else None)
    if result.returncode:
        # Compose configuration output can contain passwords. Never print it.
        raise RuntimeError(f"Command failed ({result.returncode}): {' '.join(map(str, args[:4]))}")
    return result.stdout.strip() if capture else ""


def wait_for_command(args, capture=True):
    for attempt in range(10):
        try:
            return run(args, capture)
        except RuntimeError:
            if attempt == 9:
                raise
            time.sleep(2)


def local_ip(requested):
    addresses = json.loads(run(["ip", "-j", "-4", "address", "show"]))
    assigned = {item["local"] for interface in addresses for item in interface.get("addr_info", [])}
    if not requested:
        routes = json.loads(run(["ip", "-j", "-4", "route", "get", "1.1.1.1"]))
        requested = routes[0].get("prefsrc", "")
    address = ipaddress.IPv4Address(requested)
    if address.is_loopback or address.is_unspecified or address.is_multicast or requested not in assigned:
        raise ValueError("Choose an IPv4 address currently assigned to this Linux machine.")
    return str(address)


def compose_args(project, files=None):
    args = ["docker", "compose", "--project-directory", project["directory"], "-p", project["name"]]
    for file in files or project["files"]:
        args += ["-f", str(file)]
    return args


def discover(state_dir):
    containers = {}
    for role, name in {"api": "focustime_server-api-1", "web": "focustime_website-web-1",
                       "website": "focustime_website-website-1", "admin": "focustime_admin-admin-1"}.items():
        result = subprocess.run(["docker", "inspect", name], capture_output=True, text=True)
        if result.returncode == 0:
            containers[role] = json.loads(result.stdout)[0]
        elif role != "admin":
            raise RuntimeError(f"Required rehearsal container not found: {name}")

    projects = {}
    for role, container in containers.items():
        labels = container["Config"]["Labels"]
        name = labels["com.docker.compose.project"]
        if name not in projects:
            saved = state_dir / f"{name}.sources.json"
            if saved.is_file():
                project = json.loads(saved.read_text())
            else:
                project = {"name": name, "directory": labels["com.docker.compose.project.working_dir"],
                           "files": labels["com.docker.compose.project.config_files"].split(",")}
            if not all(Path(file).is_file() for file in project["files"]):
                raise RuntimeError(f"Compose source file is missing for {name}.")
            project["roles"] = {}
            project["host_network"] = {}
            project["model"] = json.loads(run(compose_args(project) + ["config", "--format", "json"]))
            projects[name] = project
        projects[name]["roles"][role] = labels["com.docker.compose.service"]
        projects[name]["host_network"][role] = container["HostConfig"]["NetworkMode"] == "host"
    return containers, list(projects.values())


def host_path(container, destination):
    for mount in sorted(container["Mounts"], key=lambda item: len(item["Destination"]), reverse=True):
        root = mount["Destination"].rstrip("/")
        if mount["Type"] == "bind" and (destination == root or destination.startswith(root + "/")):
            return Path(mount["Source"]) / destination[len(root):].lstrip("/")
    raise RuntimeError(f"No host bind mount found for {destination}.")


def rewrite_nginx(text, ip, api_host="127.0.0.1"):
    # Host-network Nginx uses loopback; bridge-network Nginx uses the host's LAN binding.
    text = re.sub(r"(proxy_pass\s+http://)(?:\d{1,3}\.){3}\d{1,3}(:5080\b)",
                  r"\g<1>" + api_host + r"\2", text)
    text = re.sub(r"(listen\s+)(?:\d{1,3}\.){3}\d{1,3}(:)", r"\g<1>" + ip + r"\2", text)
    return re.sub(r"(server_name\s+)([^;]+)(;)",
                  lambda match: match[1] + re.sub(r"\b(?:\d{1,3}\.){3}\d{1,3}\b", ip, match[2]) + match[3], text)


def nginx_files(container):
    paths = set()
    for mount in container["Mounts"]:
        if mount["Type"] != "bind" or not mount["Destination"].startswith("/etc/nginx/"):
            continue
        source = Path(mount["Source"])
        if source.is_file() and source.suffix == ".conf":
            paths.add(source)
        elif source.is_dir():
            paths.update(source.rglob("*.conf"))
    if not paths:
        raise RuntimeError(f"No mounted Nginx configuration found for {container['Name']}.")
    return sorted(paths)


def escaped_model(value):
    # The normalized Compose model has already expanded variables, including passwords.
    if isinstance(value, str):
        return value.replace("$", "$$")
    if isinstance(value, dict):
        return {key: escaped_model(item) for key, item in value.items()}
    if isinstance(value, list):
        return [escaped_model(item) for item in value]
    return value


def configure_model(project, ip, certificate):
    model = copy.deepcopy(project["model"])
    for role, name in project["roles"].items():
        service = model["services"][name]
        for port in service.get("ports", []):
            host = port.get("host_ip", "")
            if host and host != "::" and ":" not in host:
                address = ipaddress.IPv4Address(host)
                if not address.is_loopback and not address.is_unspecified:
                    port["host_ip"] = ip
        if role == "api":
            remaining = [port for port in service.get("ports", []) if int(port["target"]) != 8080]
            service["ports"] = remaining + [
                {"target": 8080, "published": "5080", "host_ip": host, "protocol": "tcp"}
                for host in ("127.0.0.1", ip)]
        if role == "website":
            origin = f"https://{ip}:8443"
            service.setdefault("environment", {}).update({"FOCUSTIME_API_BASE_URL": origin,
                "FOCUSTIME_WEBSITE_ORIGIN": origin, "NODE_EXTRA_CA_CERTS": "/run/focustime-lab/ca.crt"})
            mounts = service.setdefault("volumes", [])
            mounts[:] = [mount for mount in mounts if mount["target"] != "/run/focustime-lab/ca.crt"]
            mounts.append({"type": "bind", "source": str(certificate),
                           "target": "/run/focustime-lab/ca.crt", "read_only": True})
        if role == "admin" and "FOCUSTIME_API_TARGET" in service.get("environment", {}):
            host = "127.0.0.1" if project.get("host_network", {}).get(role, True) else ip
            service["environment"]["FOCUSTIME_API_TARGET"] = f"http://{host}:5080"
    return model


def write_private(path, text):
    path.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
    descriptor, temporary = tempfile.mkstemp(dir=path.parent)
    try:
        with os.fdopen(descriptor, "w") as output:
            output.write(text)
        os.replace(temporary, path)
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)


def ensure_certificate(certificate, key, ip):
    if certificate.is_file() and key.is_file():
        good_ip = subprocess.run(["openssl", "verify", "-CAfile", str(certificate), "-verify_ip", ip,
                                  str(certificate)], capture_output=True).returncode == 0
        good_date = subprocess.run(["openssl", "x509", "-in", str(certificate), "-noout", "-checkend", "86400"],
                                   capture_output=True).returncode == 0
        if good_ip and good_date:
            return
    certificate.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=certificate.parent) as scratch:
        crt, private = Path(scratch) / "cert.crt", Path(scratch) / "cert.key"
        run(["openssl", "req", "-x509", "-newkey", "rsa:3072", "-sha256", "-days", "365", "-nodes",
             "-out", str(crt), "-keyout", str(private), "-subj", f"/O=FocusTime Local VM/CN={ip}",
             "-addext", f"subjectAltName=IP:{ip},IP:127.0.0.1,DNS:localhost",
             "-addext", "basicConstraints=critical,CA:TRUE"])
        os.chmod(private, 0o600)
        os.chmod(crt, 0o644)
        os.replace(private, key)
        os.replace(crt, certificate)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("ip", nargs="?", help="New IPv4 address; omitted means detect the default route")
    parser.add_argument("--dry-run", action="store_true", help="Inspect and print the plan without changes")
    args = parser.parse_args()
    if sys.platform != "linux" or os.geteuid() != 0:
        raise RuntimeError("Run this on the Ubuntu VM with sudo python3 scripts/set-linux-lab-ip.py.")
    for tool in ("docker", "ip", "openssl", "curl"):
        if not shutil.which(tool):
            raise RuntimeError(f"Missing prerequisite: {tool}")
    ip = local_ip(args.ip)
    state = Path(__file__).resolve().parent.parent / ".artifacts" / "linux-lab-ip"
    containers, projects = discover(state)
    configurations, certificates, https_checks = {}, set(), []
    for role in ("web", "admin"):
        if role not in containers:
            continue
        container = containers[role]
        api_host = "127.0.0.1" if container["HostConfig"]["NetworkMode"] == "host" else ip
        for path in nginx_files(container):
            text = path.read_text()
            configurations[path] = rewrite_nginx(text, ip, api_host)
            crt = re.search(r"\bssl_certificate\s+([^;\s]+)\s*;", text)
            key = re.search(r"\bssl_certificate_key\s+([^;\s]+)\s*;", text)
            if crt and key:
                certificate = host_path(container, crt[1])
                certificates.add((certificate, host_path(container, key[1])))
                for port in re.findall(r"\blisten\s+(?:[\d.]+:)?(\d+)\s+ssl\b", text):
                    https_checks.append((f"https://{ip}:{port}/", certificate))
    if not certificates:
        raise RuntimeError("No mounted HTTPS certificate/key pair found.")
    website_certificates = {crt for url, crt in https_checks if url == f"https://{ip}:8443/"}
    if len(website_certificates) != 1:
        raise RuntimeError("Expected one website HTTPS certificate on port 8443.")
    website_certificate = next(iter(website_certificates))
    for project in projects:
        project["new_model"] = configure_model(project, ip, website_certificate)
    print(f"New website/API origin: https://{ip}:8443", flush=True)
    print("Projects: " + ", ".join(project["name"] for project in projects), flush=True)
    print(f"Nginx files: {len(configurations)}; certificate pairs: {len(certificates)}", flush=True)
    if args.dry_run:
        print("Dry run completed. No configuration was changed.")
        return

    state.mkdir(parents=True, exist_ok=True, mode=0o700)
    os.chmod(state, 0o700)
    backup = state / (time.strftime("%Y%m%d-%H%M%S") + f"-{os.getpid()}")
    backup.mkdir(parents=True, mode=0o700)
    changed_paths = list(configurations) + [path for pair in sorted(certificates) for path in pair]
    for project in projects:
        changed_paths.append(state / f"{project['name']}.compose.json")
    manifest = {}
    for index, path in enumerate(dict.fromkeys(changed_paths)):
        if path.exists():
            destination = backup / str(index)
            shutil.copyfile(path, destination)
            os.chmod(destination, 0o600)
            manifest[str(path)] = str(destination)
    write_private(backup / "files.json", json.dumps(manifest, indent=2))
    print(f"Private backup: {backup}", flush=True)
    for project in projects:
        source_info = {key: project[key] for key in ("name", "directory", "files")}
        write_private(state / f"{project['name']}.sources.json", json.dumps(source_info, indent=2))
        # Store resolved settings privately; they can contain database passwords.
        deployment = state / f"{project['name']}.compose.json"
        write_private(deployment, json.dumps(escaped_model(project["new_model"]), indent=2))
        project["deployment"] = deployment
        run(compose_args(project, [deployment]) + ["config", "--quiet"])
    for certificate, key in certificates:
        ensure_certificate(certificate, key, ip)
    for path, text in configurations.items():
        # Bind-mounted files must retain their inode until the container is recreated.
        path.write_text(text)
    projects.sort(key=lambda project: 0 if "api" in project["roles"] else 1)
    for project in projects:
        print(f"Updating {project['name']}...", flush=True)
        services = list(project["roles"].values())
        run(compose_args(project, [project["deployment"]]) +
            ["up", "-d", "--no-deps", "--force-recreate"] + services, capture=False)
    for attempt in range(30):
        try:
            health = json.loads(run(["curl", "-fsS", "--max-time", "3", "http://127.0.0.1:5080/health/ready"]))
            if health.get("status") == "healthy" and health.get("checks", {}).get("database") == "healthy":
                break
        except (RuntimeError, ValueError):
            pass
        time.sleep(2)
    else:
        raise RuntimeError("API/database readiness failed. Backups remain in " + str(backup))
    for role in ("web", "admin"):
        if role in containers:
            wait_for_command(["docker", "exec", containers[role]["Name"], "nginx", "-t"])
    for url, certificate in https_checks:
        wait_for_command(["curl", "-fsS", "--max-time", "10", "--cacert", str(certificate), url])
    probe = ("fetch(process.env.FOCUSTIME_API_BASE_URL+'/api/v1/system/info')"
             ".then(async r=>{const b=await r.json();if(r.status!==200||b.service!=='FocusTime_Server')"
             "process.exitCode=1}).catch(e=>{console.error(e.cause?.code||e.message);process.exitCode=1})")
    wait_for_command(["docker", "exec", containers["website"]["Name"], "node", "-e", probe], capture=False)
    wait_for_command(["curl", "-fsS", "--max-time", "10", "--cacert", str(website_certificate),
         f"https://{ip}:8443/api/v1/system/info"])
    print(f"Checks passed. Website: https://{ip}:8443", flush=True)
    print(f"API: http://{ip}:5080/ (loopback also available for SSH)")
    print("Use this script again after an IP change. Generated Compose files are private in " + str(state))


if __name__ == "__main__":
    try:
        main()
    except (RuntimeError, ValueError, OSError, KeyError) as error:
        print(f"Update failed: {error}", file=sys.stderr)
        sys.exit(1)
