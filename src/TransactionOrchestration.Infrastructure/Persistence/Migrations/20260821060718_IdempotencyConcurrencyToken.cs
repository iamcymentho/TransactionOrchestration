using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TransactionOrchestration.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class IdempotencyConcurrencyToken : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<uint>(
                name: "xmin",
                table: "IdempotencyKeys",
                type: "xid",
                rowVersion: true,
                nullable: false,
                defaultValue: 0u);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "xmin",
                table: "IdempotencyKeys");
        }
    }
}
