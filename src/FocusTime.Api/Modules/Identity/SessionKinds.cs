using FocusTime.Api.Modules.Sessions.Contracts;

namespace FocusTime.Api.Modules.Identity;

public static class SessionKinds
{
    public const string Pc = "pc";
    public const string PcPolicy = "PcSession";
    public const string Web = "web";
    public const string Admin = "admin";
    public const string Replaced = "session_replaced";

    // Keep the existing website device contract. Persist the channel per session:
    // later updates to the device's display metadata cannot change old sessions.
    public static string For(DeviceRegistration device, bool administrator) => administrator ? Admin :
        device.OperatingSystem.StartsWith("Web", StringComparison.OrdinalIgnoreCase) ||
        device.OperatingSystem.Contains("Browser", StringComparison.OrdinalIgnoreCase) ? Web : Pc;

    public static AuthFault Revoked(LoginSession session) => session.RevocationReason == Replaced
        ? new(401, Replaced, "This account signed in on another PC. Please sign in again.")
        : new(401, "invalid_session", "Please sign in again.");
}
