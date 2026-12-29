using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CompGateApi.Data.Migrations
{
    /// <inheritdoc />
    public partial class TransactionAuthorizations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TransactionAuthorizations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<int>(type: "int", nullable: false),
                    CompanyId = table.Column<int>(type: "int", nullable: false),
                    SessionIdHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    TransactionType = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    TransactionId = table.Column<int>(type: "int", nullable: false),
                    TransactionHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    GrantHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    ExecutingResource = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    FailedAttempts = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    AuthorizedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ConsumedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Version = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TransactionAuthorizations", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TransactionAuthorizations_ExecutingResource",
                table: "TransactionAuthorizations",
                column: "ExecutingResource",
                unique: true,
                filter: "[ExecutingResource] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_TransactionAuthorizations_ExpiresAt",
                table: "TransactionAuthorizations",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_TransactionAuthorizations_GrantHash",
                table: "TransactionAuthorizations",
                column: "GrantHash",
                unique: true,
                filter: "[GrantHash] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TransactionAuthorizations");
        }
    }
}
