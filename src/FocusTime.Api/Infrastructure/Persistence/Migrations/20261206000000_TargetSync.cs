using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace FocusTime.Api.Infrastructure.Persistence.Migrations;

// Raw SQL follows the existing website-rule sync tables; these are account-owned sync aggregates.
[DbContext(typeof(AppDbContext))]
[Migration("20261206000000_TargetSync")]
public sealed class TargetSync : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE focus.target_sync_states(
            user_id uuid PRIMARY KEY REFERENCES identity.users("Id") ON DELETE CASCADE,
            revision bigint NOT NULL DEFAULT 0 CHECK(revision >= 0));
        CREATE TABLE focus.targets(
            user_id uuid NOT NULL REFERENCES identity.users("Id") ON DELETE CASCADE,
            target_id text NOT NULL CHECK(length(target_id) BETWEEN 1 AND 128),
            revision bigint NOT NULL CHECK(revision > 0),
            bundle jsonb,
            bundle_hash varchar(64),
            PRIMARY KEY(user_id,target_id),
            UNIQUE(user_id,revision));
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE focus.targets; DROP TABLE focus.target_sync_states;");
}
