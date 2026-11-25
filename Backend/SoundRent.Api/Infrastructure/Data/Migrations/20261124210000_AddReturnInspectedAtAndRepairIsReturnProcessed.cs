using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SoundRent.Api.Infrastructure.Data;

#nullable disable

namespace SoundRent.Api.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Adds ReturnInspectedAt so equipment added after a return is distinguishable from
    /// equipment that was checked during a return registration.
    /// Also repairs false-positive IsReturnProcessed values created by UPDATE treating
    /// empty accessory lists as "fully returned".
    /// </summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261124210000_AddReturnInspectedAtAndRepairIsReturnProcessed")]
    public class AddReturnInspectedAtAndRepairIsReturnProcessed : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ReturnInspectedAt",
                table: "LoanedEquipmentNotes",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReturnInspectedAt",
                table: "OrderLoanedEquipments",
                type: "timestamp with time zone",
                nullable: true);

            // --- Safe data repair (does not delete return records / quantities / notes) ---
            //
            // False-positive IsReturnProcessed: flag is true but the order has no return
            // evidence (no returned notes, no ReturnedQuantity > 0). Typical cause: auto-save
            // UPDATE with an empty accessory list. Clear the flag only for those rows.
            migrationBuilder.Sql(
                """
                UPDATE "Orders" AS o
                SET "IsReturnProcessed" = FALSE
                WHERE o."IsReturnProcessed" = TRUE
                  AND NOT EXISTS (
                      SELECT 1
                      FROM "OrderLoanedEquipments" AS le
                      WHERE le."OrderId" = o."Id"
                        AND le."ReturnedQuantity" > 0
                  )
                  AND NOT EXISTS (
                      SELECT 1
                      FROM "OrderLoanedEquipments" AS le
                      INNER JOIN "LoanedEquipmentNotes" AS n ON n."OrderLoanedEquipmentId" = le."Id"
                      WHERE le."OrderId" = o."Id"
                        AND n."IsReturned" = TRUE
                  );
                """);

            // Genuine returns (any returned note or ReturnedQuantity > 0): ensure the order
            // flag is set, and backfill ReturnInspectedAt on every assigned note / quantity
            // line on that order so outstanding items keep red indicators after upgrade.
            migrationBuilder.Sql(
                """
                UPDATE "Orders" AS o
                SET "IsReturnProcessed" = TRUE
                WHERE o."IsReturnProcessed" = FALSE
                  AND (
                      EXISTS (
                          SELECT 1
                          FROM "OrderLoanedEquipments" AS le
                          WHERE le."OrderId" = o."Id"
                            AND le."ReturnedQuantity" > 0
                      )
                      OR EXISTS (
                          SELECT 1
                          FROM "OrderLoanedEquipments" AS le
                          INNER JOIN "LoanedEquipmentNotes" AS n ON n."OrderLoanedEquipmentId" = le."Id"
                          WHERE le."OrderId" = o."Id"
                            AND n."IsReturned" = TRUE
                      )
                  );
                """);

            migrationBuilder.Sql(
                """
                UPDATE "LoanedEquipmentNotes" AS n
                SET "ReturnInspectedAt" = COALESCE(
                    n."ReturnedAt",
                    (
                        SELECT MAX(n2."ReturnedAt")
                        FROM "LoanedEquipmentNotes" AS n2
                        INNER JOIN "OrderLoanedEquipments" AS le2 ON le2."Id" = n2."OrderLoanedEquipmentId"
                        WHERE le2."OrderId" = le."OrderId"
                          AND n2."ReturnedAt" IS NOT NULL
                    ),
                    le."ReturnedAt",
                    le."AddedAt",
                    o."CreatedAt"
                )
                FROM "OrderLoanedEquipments" AS le
                INNER JOIN "Orders" AS o ON o."Id" = le."OrderId"
                WHERE n."OrderLoanedEquipmentId" = le."Id"
                  AND n."ReturnInspectedAt" IS NULL
                  AND NULLIF(BTRIM(n."Content"), '') IS NOT NULL
                  AND (
                      o."IsReturnProcessed" = TRUE
                      OR le."ReturnedQuantity" > 0
                      OR EXISTS (
                          SELECT 1
                          FROM "LoanedEquipmentNotes" AS nx
                          INNER JOIN "OrderLoanedEquipments" AS lex ON lex."Id" = nx."OrderLoanedEquipmentId"
                          WHERE lex."OrderId" = le."OrderId"
                            AND nx."IsReturned" = TRUE
                      )
                  );
                """);

            migrationBuilder.Sql(
                """
                UPDATE "OrderLoanedEquipments" AS le
                SET "ReturnInspectedAt" = COALESCE(
                    le."ReturnedAt",
                    le."AddedAt",
                    o."CreatedAt"
                )
                FROM "Orders" AS o
                WHERE le."OrderId" = o."Id"
                  AND le."ReturnInspectedAt" IS NULL
                  AND NOT EXISTS (
                      SELECT 1
                      FROM "LoanedEquipmentNotes" AS n
                      WHERE n."OrderLoanedEquipmentId" = le."Id"
                        AND NULLIF(BTRIM(n."Content"), '') IS NOT NULL
                  )
                  AND (
                      o."IsReturnProcessed" = TRUE
                      OR le."ReturnedQuantity" > 0
                  );
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ReturnInspectedAt",
                table: "LoanedEquipmentNotes");

            migrationBuilder.DropColumn(
                name: "ReturnInspectedAt",
                table: "OrderLoanedEquipments");
        }
    }
}
