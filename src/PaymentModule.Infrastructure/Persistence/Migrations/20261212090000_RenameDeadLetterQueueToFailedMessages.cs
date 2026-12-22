using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PaymentModule.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Brings the database in line with the <c>FailedMessage</c> entity.
    ///
    /// Migration 20260305194918 renamed the entity DeadLetterQueue → FailedMessage in the
    /// model snapshot, but its Up() never touched that table, so every database still has
    /// "DeadLetterQueue" and every write to FailedMessages failed with
    /// <c>relation "FailedMessages" does not exist</c> (poison messages were lost).
    ///
    /// Written by hand because the snapshot already describes the target shape.
    /// Guarded so it is safe on any database:
    ///   - "DeadLetterQueue" present → renamed in place, rows kept.
    ///   - neither table present     → "FailedMessages" created.
    ///   - "FailedMessages" present  → nothing to do.
    ///
    /// The old nullable "RefundId" column (and its index) is kept so no historic data is lost;
    /// EF does not map it and new rows leave it NULL.
    /// </summary>
    public partial class RenameDeadLetterQueueToFailedMessages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF to_regclass('""FailedMessages""') IS NOT NULL THEN
        RETURN;
    END IF;

    IF to_regclass('""DeadLetterQueue""') IS NOT NULL THEN
        ALTER TABLE ""DeadLetterQueue"" RENAME TO ""FailedMessages"";
        ALTER TABLE ""FailedMessages"" RENAME CONSTRAINT ""PK_DeadLetterQueue"" TO ""PK_FailedMessages"";
        ALTER TABLE ""FailedMessages"" RENAME COLUMN ""SourceQueue"" TO ""Source"";

        -- Every row written before this change came from a RabbitMQ consumer.
        ALTER TABLE ""FailedMessages"" ADD COLUMN ""CommunicationType"" character varying(20) NOT NULL DEFAULT 'RabbitMq';
        ALTER TABLE ""FailedMessages"" ALTER COLUMN ""CommunicationType"" DROP DEFAULT;

        ALTER INDEX IF EXISTS ""idx_dlq_message_type"" RENAME TO ""idx_failedmsg_message_type"";
        ALTER INDEX IF EXISTS ""idx_dlq_resolved"" RENAME TO ""idx_failedmsg_resolved"";
    ELSE
        CREATE TABLE ""FailedMessages"" (
            ""Id"" uuid NOT NULL,
            ""MessageType"" character varying(100) NOT NULL,
            ""Source"" character varying(255) NOT NULL,
            ""CommunicationType"" character varying(20) NOT NULL,
            ""Payload"" jsonb NOT NULL,
            ""FailureReason"" character varying(2000) NOT NULL,
            ""RetryCount"" integer NOT NULL,
            ""CreatedAt"" timestamp with time zone NOT NULL,
            ""LastAttemptAt"" timestamp with time zone NOT NULL,
            ""Resolved"" boolean NOT NULL DEFAULT FALSE,
            CONSTRAINT ""PK_FailedMessages"" PRIMARY KEY (""Id"")
        );
    END IF;

    CREATE INDEX IF NOT EXISTS ""idx_failedmsg_comm_type"" ON ""FailedMessages"" (""CommunicationType"");
    CREATE INDEX IF NOT EXISTS ""idx_failedmsg_message_type"" ON ""FailedMessages"" (""MessageType"");
    CREATE INDEX IF NOT EXISTS ""idx_failedmsg_resolved"" ON ""FailedMessages"" (""Resolved"");
END $$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF to_regclass('""FailedMessages""') IS NULL OR to_regclass('""DeadLetterQueue""') IS NOT NULL THEN
        RETURN;
    END IF;

    DROP INDEX IF EXISTS ""idx_failedmsg_comm_type"";
    ALTER INDEX IF EXISTS ""idx_failedmsg_message_type"" RENAME TO ""idx_dlq_message_type"";
    ALTER INDEX IF EXISTS ""idx_failedmsg_resolved"" RENAME TO ""idx_dlq_resolved"";

    ALTER TABLE ""FailedMessages"" DROP COLUMN ""CommunicationType"";
    ALTER TABLE ""FailedMessages"" RENAME COLUMN ""Source"" TO ""SourceQueue"";
    ALTER TABLE ""FailedMessages"" ADD COLUMN IF NOT EXISTS ""RefundId"" uuid NULL;
    ALTER TABLE ""FailedMessages"" RENAME CONSTRAINT ""PK_FailedMessages"" TO ""PK_DeadLetterQueue"";
    ALTER TABLE ""FailedMessages"" RENAME TO ""DeadLetterQueue"";
END $$;");
        }
    }
}
