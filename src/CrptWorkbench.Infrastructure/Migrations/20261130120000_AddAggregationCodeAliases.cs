using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CrptWorkbench.Infrastructure.Migrations;

[DbContext(typeof(WorkbenchDbContext))]
[Migration("20261130120000_AddAggregationCodeAliases")]
public sealed class AddAggregationCodeAliases : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE AggregationTreeAliases (
          JobId TEXT NOT NULL REFERENCES AggregationTreeJobs(Id) ON DELETE CASCADE,
          OriginalCode TEXT NOT NULL COLLATE BINARY, ResolvedCode TEXT NOT NULL COLLATE BINARY,
          PRIMARY KEY(JobId,OriginalCode));
        CREATE INDEX IX_AggregationTreeAliases_Resolved ON AggregationTreeAliases(JobId,ResolvedCode);
        CREATE TABLE AggregationTreeStageAliases (
          JobId TEXT NOT NULL, BatchId TEXT NOT NULL,
          OriginalCode TEXT NOT NULL COLLATE BINARY, ResolvedCode TEXT NOT NULL COLLATE BINARY,
          PRIMARY KEY(JobId,BatchId,OriginalCode));
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE AggregationTreeStageAliases;
        DROP TABLE AggregationTreeAliases;
        """);
}