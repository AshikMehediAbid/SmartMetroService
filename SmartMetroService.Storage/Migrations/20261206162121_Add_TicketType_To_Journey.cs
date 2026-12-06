using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartMetroService.Storage.Migrations
{
    /// <inheritdoc />
    public partial class Add_TicketType_To_Journey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "TicketType",
                table: "Journeys",
                type: "int",
                nullable: false,
                defaultValue: 2);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Journeys_TicketType_Id",
                table: "Journeys",
                sql: "([TicketType] = 2 AND [RapidPassId] IS NOT NULL AND [TicketId] IS NULL) OR ([TicketType] = 1 AND [TicketId] IS NOT NULL AND [RapidPassId] IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Journeys_TicketType_Id",
                table: "Journeys");

            migrationBuilder.DropColumn(
                name: "TicketType",
                table: "Journeys");
        }
    }
}
