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
            migrationBuilder.DropIndex(
                name: "IX_Journeys_TicketId",
                table: "Journeys");

            migrationBuilder.AddColumn<int>(
                name: "TicketType",
                table: "Journeys",
                type: "int",
                nullable: false,
                defaultValue: 2);

            // Legacy one-time rows, written before TicketType existed. Rows with both or neither id still fail the CHECK on purpose.
            migrationBuilder.Sql("UPDATE [Journeys] SET [TicketType] = 1 WHERE [TicketId] IS NOT NULL AND [RapidPassId] IS NULL;");

            migrationBuilder.CreateIndex(
                name: "IX_Journeys_RapidPassId_Open",
                table: "Journeys",
                column: "RapidPassId",
                unique: true,
                filter: "[RapidPassId] IS NOT NULL AND [JourneyStatus] = 2");

            migrationBuilder.CreateIndex(
                name: "IX_Journeys_TicketId",
                table: "Journeys",
                column: "TicketId",
                unique: true,
                filter: "[TicketId] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Journeys_TicketType_Id",
                table: "Journeys",
                sql: "([TicketType] = 2 AND [RapidPassId] IS NOT NULL AND [TicketId] IS NULL) OR ([TicketType] = 1 AND [TicketId] IS NOT NULL AND [RapidPassId] IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Journeys_RapidPassId_Open",
                table: "Journeys");

            migrationBuilder.DropIndex(
                name: "IX_Journeys_TicketId",
                table: "Journeys");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Journeys_TicketType_Id",
                table: "Journeys");

            migrationBuilder.DropColumn(
                name: "TicketType",
                table: "Journeys");

            migrationBuilder.CreateIndex(
                name: "IX_Journeys_TicketId",
                table: "Journeys",
                column: "TicketId");
        }
    }
}
