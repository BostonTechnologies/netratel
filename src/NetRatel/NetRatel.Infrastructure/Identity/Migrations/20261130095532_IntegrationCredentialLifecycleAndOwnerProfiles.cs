using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetRatel.Infrastructure.Identity.Migrations
{
    /// <inheritdoc />
    public partial class IntegrationCredentialLifecycleAndOwnerProfiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "KeyGeneration",
                table: "IntegrationCredentials",
                type: "bigint",
                nullable: false,
                defaultValue: 1L);

            migrationBuilder.AddColumn<long>(
                name: "LatestKeyGeneration",
                table: "IntegrationCredentials",
                type: "bigint",
                nullable: false,
                defaultValue: 1L);

            migrationBuilder.AddColumn<string>(
                name: "PendingSecretHash",
                table: "IntegrationCredentials",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PendingTokenPrefix",
                table: "IntegrationCredentials",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProtectedRotationDelivery",
                table: "IntegrationCredentials",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RotationAcknowledgedAtUtc",
                table: "IntegrationCredentials",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RotationDeadlineUtc",
                table: "IntegrationCredentials",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RotationExpectedRevision",
                table: "IntegrationCredentials",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RotationMode",
                table: "IntegrationCredentials",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RotationRequestId",
                table: "IntegrationCredentials",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DetailsJson",
                table: "IntegrationCredentialLifecycleEvents",
                type: "text",
                nullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "Action", table: "IntegrationCredentialLifecycleEvents", type: "character varying(40)", maxLength: 40,
                nullable: false, oldClrType: typeof(string), oldType: "character varying(16)", oldMaxLength: 16);

            migrationBuilder.AddColumn<string>(
                name: "ExternalDisplayName",
                table: "ApplicationPrincipals",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExternalEmail",
                table: "ApplicationPrincipals",
                type: "character varying(320)",
                maxLength: 320,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_IntegrationCredentials_PendingSecretHash",
                table: "IntegrationCredentials",
                column: "PendingSecretHash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "Action", table: "IntegrationCredentialLifecycleEvents", type: "character varying(16)", maxLength: 16,
                nullable: false, oldClrType: typeof(string), oldType: "character varying(40)", oldMaxLength: 40);
            migrationBuilder.DropIndex(
                name: "IX_IntegrationCredentials_PendingSecretHash",
                table: "IntegrationCredentials");

            migrationBuilder.DropColumn(
                name: "KeyGeneration",
                table: "IntegrationCredentials");

            migrationBuilder.DropColumn(
                name: "LatestKeyGeneration",
                table: "IntegrationCredentials");

            migrationBuilder.DropColumn(
                name: "PendingSecretHash",
                table: "IntegrationCredentials");

            migrationBuilder.DropColumn(
                name: "PendingTokenPrefix",
                table: "IntegrationCredentials");

            migrationBuilder.DropColumn(
                name: "ProtectedRotationDelivery",
                table: "IntegrationCredentials");

            migrationBuilder.DropColumn(
                name: "RotationAcknowledgedAtUtc",
                table: "IntegrationCredentials");

            migrationBuilder.DropColumn(
                name: "RotationDeadlineUtc",
                table: "IntegrationCredentials");

            migrationBuilder.DropColumn(
                name: "RotationExpectedRevision",
                table: "IntegrationCredentials");

            migrationBuilder.DropColumn(
                name: "RotationMode",
                table: "IntegrationCredentials");

            migrationBuilder.DropColumn(
                name: "RotationRequestId",
                table: "IntegrationCredentials");

            migrationBuilder.DropColumn(
                name: "DetailsJson",
                table: "IntegrationCredentialLifecycleEvents");

            migrationBuilder.DropColumn(
                name: "ExternalDisplayName",
                table: "ApplicationPrincipals");

            migrationBuilder.DropColumn(
                name: "ExternalEmail",
                table: "ApplicationPrincipals");
        }
    }
}
