using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FocusTime.Api.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SinglePcSession : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ClientKind",
                schema: "identity",
                table: "sessions",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "pc");

            migrationBuilder.AddColumn<string>(
                name: "RevocationReason",
                schema: "identity",
                table: "sessions",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            // Preserve website/admin logins and collapse legacy PC sessions
            // before installing the database uniqueness boundary. No user data
            // or synchronization outbox rows are removed.
            migrationBuilder.Sql("""
                UPDATE identity.sessions AS s
                SET "ClientKind" = CASE
                    WHEN NOT EXISTS (SELECT 1 FROM identity.refresh_credentials r WHERE r."SessionId" = s."Id") THEN 'admin'
                    WHEN lower(d."OperatingSystem") LIKE 'web%' OR lower(d."OperatingSystem") LIKE '%browser%' THEN 'web'
                    ELSE 'pc' END
                FROM identity.devices AS d WHERE d."Id" = s."DeviceId";

                WITH ranked AS (
                    SELECT "Id", row_number() OVER (PARTITION BY "UserId" ORDER BY "CreatedAtUtc" DESC, "Id" DESC) AS rank
                    FROM identity.sessions WHERE "ClientKind" = 'pc' AND "RevokedAtUtc" IS NULL
                )
                UPDATE identity.sessions AS s SET "RevokedAtUtc" = CURRENT_TIMESTAMP, "RevocationReason" = 'session_replaced'
                FROM ranked WHERE ranked."Id" = s."Id" AND ranked.rank > 1;
                """);

            migrationBuilder.CreateIndex(
                name: "ux_sessions_one_pc",
                schema: "identity",
                table: "sessions",
                columns: new[] { "UserId", "ClientKind" },
                unique: true,
                filter: "\"ClientKind\" = 'pc' AND \"RevokedAtUtc\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_sessions_one_pc",
                schema: "identity",
                table: "sessions");

            migrationBuilder.DropColumn(
                name: "ClientKind",
                schema: "identity",
                table: "sessions");

            migrationBuilder.DropColumn(
                name: "RevocationReason",
                schema: "identity",
                table: "sessions");
        }
    }
}
