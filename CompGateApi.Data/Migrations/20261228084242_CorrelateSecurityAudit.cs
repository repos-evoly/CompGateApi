using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CompGateApi.Data.Migrations
{
    /// <inheritdoc />
    public partial class CorrelateSecurityAudit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AuthenticationStatus",
                table: "AuditLogs",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AuthorizationStatus",
                table: "AuditLogs",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BankReference",
                table: "AuditLogs",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BusinessOutcome",
                table: "AuditLogs",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ClientIpAddress",
                table: "AuditLogs",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ClientPort",
                table: "AuditLogs",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ClientType",
                table: "AuditLogs",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CorrelationId",
                table: "AuditLogs",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeviceCorrelationId",
                table: "AuditLogs",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FailureCode",
                table: "AuditLogs",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LoginEventId",
                table: "AuditLogs",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "MfaVerifiedAt",
                table: "AuditLogs",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SessionCorrelationId",
                table: "AuditLogs",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TokenId",
                table: "AuditLogs",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TransactionId",
                table: "AuditLogs",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WafRequestId",
                table: "AuditLogs",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_AuditLogs_CorrelationId",
                table: "AuditLogs",
                column: "CorrelationId");

            migrationBuilder.CreateIndex(
                name: "IX_AuditLogs_SessionCorrelationId",
                table: "AuditLogs",
                column: "SessionCorrelationId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_AuditLogs_CorrelationId",
                table: "AuditLogs");

            migrationBuilder.DropIndex(
                name: "IX_AuditLogs_SessionCorrelationId",
                table: "AuditLogs");

            migrationBuilder.DropColumn(
                name: "AuthenticationStatus",
                table: "AuditLogs");

            migrationBuilder.DropColumn(
                name: "AuthorizationStatus",
                table: "AuditLogs");

            migrationBuilder.DropColumn(
                name: "BankReference",
                table: "AuditLogs");

            migrationBuilder.DropColumn(
                name: "BusinessOutcome",
                table: "AuditLogs");

            migrationBuilder.DropColumn(
                name: "ClientIpAddress",
                table: "AuditLogs");

            migrationBuilder.DropColumn(
                name: "ClientPort",
                table: "AuditLogs");

            migrationBuilder.DropColumn(
                name: "ClientType",
                table: "AuditLogs");

            migrationBuilder.DropColumn(
                name: "CorrelationId",
                table: "AuditLogs");

            migrationBuilder.DropColumn(
                name: "DeviceCorrelationId",
                table: "AuditLogs");

            migrationBuilder.DropColumn(
                name: "FailureCode",
                table: "AuditLogs");

            migrationBuilder.DropColumn(
                name: "LoginEventId",
                table: "AuditLogs");

            migrationBuilder.DropColumn(
                name: "MfaVerifiedAt",
                table: "AuditLogs");

            migrationBuilder.DropColumn(
                name: "SessionCorrelationId",
                table: "AuditLogs");

            migrationBuilder.DropColumn(
                name: "TokenId",
                table: "AuditLogs");

            migrationBuilder.DropColumn(
                name: "TransactionId",
                table: "AuditLogs");

            migrationBuilder.DropColumn(
                name: "WafRequestId",
                table: "AuditLogs");

        }
    }
}
