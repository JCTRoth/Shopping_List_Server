using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ShoppingListServer.Migrations
{
    /// <inheritdoc />
    public partial class ReplaceObjectStorageWithPostgresBytea : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("UPDATE \"Users\" SET \"ProfilePictureInfoId\" = NULL;");
            migrationBuilder.Sql("DELETE FROM \"ImageInfo\";");

            migrationBuilder.CreateTable(
                name: "ProfilePictureData",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "text", nullable: false),
                    Data = table.Column<byte[]>(type: "bytea", nullable: false),
                    ContentType = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProfilePictureData", x => x.UserId);
                    table.ForeignKey(
                        name: "FK_ProfilePictureData_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProfilePictureData");
        }
    }
}
