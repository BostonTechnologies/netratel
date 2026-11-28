using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetRatel.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRecurringJobSchedules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastScheduleOccurrenceAtUtc",
                table: "Jobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastScheduleOccurrenceJson",
                table: "Jobs",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NextScheduledAtUtc",
                table: "Jobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ScheduleActivation",
                table: "Jobs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<long>(
                name: "ScheduleRevision",
                table: "Jobs",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<long>(
                name: "ScheduleRevision",
                table: "JobRuns",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ScheduledExecutionStartedAtUtc",
                table: "JobRuns",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ScheduledForUtc",
                table: "JobRuns",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "JobScheduleOccurrences",
                columns: table => new
                {
                    JobId = table.Column<long>(type: "bigint", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    ScheduledAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    TenantId = table.Column<int>(type: "integer", nullable: false),
                    Outcome = table.Column<int>(type: "integer", nullable: false),
                    LeaseToken = table.Column<Guid>(type: "uuid", nullable: true),
                    LeaseUntilUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ClaimedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ResolvedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    AdmittedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    MissedThroughUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ParentRunId = table.Column<long>(type: "bigint", nullable: true),
                    Reason = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_JobScheduleOccurrences", x => new { x.JobId, x.Revision, x.ScheduledAtUtc });
                    table.CheckConstraint("CK_JobScheduleOccurrences_Admission", "(\"Outcome\" = 1 AND \"ParentRunId\" IS NOT NULL AND \"AdmittedAtUtc\" IS NOT NULL)\nOR (\"Outcome\" <> 1 AND \"ParentRunId\" IS NULL AND \"AdmittedAtUtc\" IS NULL)");
                    table.CheckConstraint("CK_JobScheduleOccurrences_Lease", "(\"Outcome\" = 0 AND \"LeaseToken\" IS NOT NULL AND \"LeaseUntilUtc\" IS NOT NULL AND \"ResolvedAtUtc\" IS NULL)\nOR (\"Outcome\" <> 0 AND \"LeaseToken\" IS NULL AND \"LeaseUntilUtc\" IS NULL AND \"ResolvedAtUtc\" IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_JobScheduleOccurrences_JobRuns_ParentRunId",
                        column: x => x.ParentRunId,
                        principalTable: "JobRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_JobScheduleOccurrences_Jobs_JobId",
                        column: x => x.JobId,
                        principalTable: "Jobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Jobs_NextScheduledAtUtc_Id",
                table: "Jobs",
                columns: new[] { "NextScheduledAtUtc", "Id" },
                filter: "\"ScheduleActivation\" = 2 AND \"DeletedAtUtc\" IS NULL AND \"NextScheduledAtUtc\" IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Jobs_ScheduleCursor",
                table: "Jobs",
                sql: "((\"ScheduleActivation\" = 2) = (\"NextScheduledAtUtc\" IS NOT NULL))\nAND (\"ScheduleActivation\" <> 2 OR (\"ScheduleRevision\" > 0 AND \"TenantId\" IS NOT NULL AND \"TenantId\" > 0))");

            migrationBuilder.CreateIndex(
                name: "IX_JobRuns_JobId_Status",
                table: "JobRuns",
                columns: new[] { "JobId", "Status" },
                filter: "\"IsAggregate\" AND (\"StartedBy\" = 'scheduler:cron' OR \"StartedBy\" = 'hangfire:schedule')");

            migrationBuilder.CreateIndex(
                name: "IX_JobScheduleOccurrences_JobId_TenantId_ScheduledAtUtc",
                table: "JobScheduleOccurrences",
                columns: new[] { "JobId", "TenantId", "ScheduledAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_JobScheduleOccurrences_LeaseUntilUtc_JobId",
                table: "JobScheduleOccurrences",
                columns: new[] { "LeaseUntilUtc", "JobId" },
                filter: "\"Outcome\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_JobScheduleOccurrences_ParentRunId",
                table: "JobScheduleOccurrences",
                column: "ParentRunId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_JobScheduleOccurrences_ResolvedAtUtc",
                table: "JobScheduleOccurrences",
                column: "ResolvedAtUtc",
                filter: "\"ResolvedAtUtc\" IS NOT NULL");

            // Legacy options are text. A malformed, unrelated value should not
            // prevent migration or be overwritten during activation reconciliation.
            migrationBuilder.Sql("""
                CREATE FUNCTION netratel_job_options_json(value text) RETURNS jsonb
                LANGUAGE plpgsql IMMUTABLE AS $$
                BEGIN
                    RETURN value::jsonb;
                EXCEPTION WHEN data_exception THEN
                    RETURN NULL;
                END;
                $$;

                WITH stored AS MATERIALIZED (
                    SELECT "Id", netratel_job_options_json("OptionsJson")->'schedule' AS schedule
                    FROM "Jobs" WHERE "OptionsJson" IS NOT NULL AND "DeletedAtUtc" IS NULL
                )
                UPDATE "Jobs" AS job SET "ScheduleRevision" = 1,
                    "ScheduleActivation" = CASE WHEN lower(coalesce(stored.schedule->>'enabled', 'true')) = 'true' THEN 1 ELSE 3 END
                FROM stored WHERE job."Id" = stored."Id" AND job."ScheduleRevision" = 0
                    AND jsonb_typeof(stored.schedule) = 'object';

                CREATE FUNCTION netratel_guard_job_schedule() RETURNS trigger
                LANGUAGE plpgsql AS $$
                DECLARE
                    old_options jsonb := netratel_job_options_json(OLD."OptionsJson");
                    new_options jsonb := netratel_job_options_json(NEW."OptionsJson");
                BEGIN
                    IF NEW."ScheduleRevision" <= OLD."ScheduleRevision"
                       AND (OLD."ScheduleRevision" > 0 OR new_options->'schedule' ? 'cronExpression')
                       AND (old_options->'schedule' IS DISTINCT FROM new_options->'schedule'
                            OR old_options->'scheduleAuthority' IS DISTINCT FROM new_options->'scheduleAuthority'
                            OR (old_options->'schedule' IS NOT NULL AND OLD."TenantId" IS DISTINCT FROM NEW."TenantId")) THEN
                        RAISE EXCEPTION 'Job schedule configuration requires a matching schedule revision update'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_Jobs_ScheduleWriteRevision';
                    END IF;
                    RETURN NEW;
                END;
                $$;

                CREATE TRIGGER "TR_Jobs_ScheduleWriteRevision"
                BEFORE UPDATE OF "OptionsJson", "TenantId" ON "Jobs"
                FOR EACH ROW EXECUTE FUNCTION netratel_guard_job_schedule();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER "TR_Jobs_ScheduleWriteRevision" ON "Jobs";
                DROP FUNCTION netratel_guard_job_schedule();
                DROP FUNCTION netratel_job_options_json(text);
                """);

            migrationBuilder.DropTable(
                name: "JobScheduleOccurrences");

            migrationBuilder.DropIndex(
                name: "IX_Jobs_NextScheduledAtUtc_Id",
                table: "Jobs");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Jobs_ScheduleCursor",
                table: "Jobs");

            migrationBuilder.DropIndex(
                name: "IX_JobRuns_JobId_Status",
                table: "JobRuns");

            migrationBuilder.DropColumn(
                name: "LastScheduleOccurrenceAtUtc",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "LastScheduleOccurrenceJson",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "NextScheduledAtUtc",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "ScheduleActivation",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "ScheduleRevision",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "ScheduleRevision",
                table: "JobRuns");

            migrationBuilder.DropColumn(
                name: "ScheduledExecutionStartedAtUtc",
                table: "JobRuns");

            migrationBuilder.DropColumn(
                name: "ScheduledForUtc",
                table: "JobRuns");
        }
    }
}
