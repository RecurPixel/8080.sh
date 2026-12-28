using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Eighty80.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "accounts",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    email = table.Column<string>(type: "text", nullable: false),
                    plan_tier = table.Column<string>(type: "text", nullable: false, defaultValue: "free"),
                    paddle_customer_id = table.Column<string>(type: "text", nullable: true),
                    paddle_sub_id = table.Column<string>(type: "text", nullable: true),
                    paddle_last_occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    monthly_quota = table.Column<int>(type: "integer", nullable: false, defaultValue: 500),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_accounts", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "DataProtectionKeys",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    FriendlyName = table.Column<string>(type: "text", nullable: true),
                    Xml = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DataProtectionKeys", x => x.Id);
                });

            // Daily-partitioned ephemeral payloads (48h TTL via DROP TABLE)
            migrationBuilder.Sql(
                """
                CREATE TABLE event_payloads (
                    event_id UUID NOT NULL,
                    received_at TIMESTAMPTZ NOT NULL,
                    cleaned_payload JSONB NOT NULL,
                    PRIMARY KEY (event_id, received_at)
                ) PARTITION BY RANGE (received_at);
                """);

            migrationBuilder.CreateTable(
                name: "NotificationLogs",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Channel = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    Provider = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    Recipient = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Subject = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    EventName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Success = table.Column<bool>(type: "boolean", nullable: false),
                    ProviderId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Error = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    IsBulk = table.Column<bool>(type: "boolean", nullable: false),
                    BulkBatchId = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    UsedFallback = table.Column<bool>(type: "boolean", nullable: false),
                    NamedProvider = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    SentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NotificationLogs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "paddle_webhook_events",
                columns: table => new
                {
                    event_id = table.Column<string>(type: "text", nullable: false),
                    event_type = table.Column<string>(type: "text", nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    processed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_paddle_webhook_events", x => x.event_id);
                });

            migrationBuilder.CreateTable(
                name: "account_usage_monthly",
                columns: table => new
                {
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    month_start = table.Column<DateOnly>(type: "date", nullable: false),
                    events_ingested = table.Column<int>(type: "integer", nullable: false, defaultValue: 0)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_account_usage_monthly", x => new { x.account_id, x.month_start });
                    table.ForeignKey(
                        name: "FK_account_usage_monthly_accounts_account_id",
                        column: x => x.account_id,
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "endpoints",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    account_id = table.Column<Guid>(type: "uuid", nullable: true),
                    slug = table.Column<string>(type: "text", nullable: false),
                    ingest_token_hash = table.Column<string>(type: "char(64)", nullable: false),
                    manage_token_hash = table.Column<string>(type: "char(64)", nullable: false),
                    feed_token_hash = table.Column<string>(type: "char(64)", nullable: false),
                    hmac_secret_enc = table.Column<byte[]>(type: "bytea", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false, defaultValue: "active"),
                    source_preset = table.Column<string>(type: "text", nullable: false, defaultValue: "generic"),
                    allowlist_paths = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'[]'::jsonb"),
                    threshold = table.Column<float>(type: "real", nullable: false, defaultValue: 0.8f),
                    review_floor = table.Column<float>(type: "real", nullable: false, defaultValue: 0.45f),
                    max_alerts_per_min = table.Column<int>(type: "integer", nullable: false, defaultValue: 10),
                    ai_provider = table.Column<string>(type: "text", nullable: false, defaultValue: "default"),
                    ai_model = table.Column<string>(type: "text", nullable: true),
                    ai_endpoint_url = table.Column<string>(type: "text", nullable: true),
                    ai_api_key_enc = table.Column<byte[]>(type: "bytea", nullable: true),
                    active_rule_version = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_endpoints", x => x.id);
                    table.CheckConstraint("ck_endpoints_review_floor", "review_floor >= 0 AND review_floor < threshold");
                    table.CheckConstraint("ck_endpoints_source_preset", "source_preset IN ('generic','stripe','github','sentry','paddle','stdwebhooks','notify')");
                    table.CheckConstraint("ck_endpoints_status", "status IN ('active','paused','expired')");
                    table.CheckConstraint("ck_endpoints_threshold", "threshold BETWEEN 0.05 AND 0.99");
                    table.ForeignKey(
                        name: "FK_endpoints_accounts_account_id",
                        column: x => x.account_id,
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "analytics_hourly",
                columns: table => new
                {
                    endpoint_id = table.Column<Guid>(type: "uuid", nullable: false),
                    bucket_hour = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    total_in = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    forwarded_cnt = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    review_cnt = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    quarantined_cnt = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    unscored_cnt = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    failed_deliveries = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    feedback_fp = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    feedback_fn = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    score_buckets = table.Column<int[]>(type: "integer[]", nullable: false, defaultValueSql: "'{0,0,0,0,0,0,0,0,0,0}'::integer[]"),
                    decision_ms_sum = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    scored_cnt = table.Column<int>(type: "integer", nullable: false, defaultValue: 0)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_analytics_hourly", x => new { x.endpoint_id, x.bucket_hour });
                    table.ForeignKey(
                        name: "FK_analytics_hourly_endpoints_endpoint_id",
                        column: x => x.endpoint_id,
                        principalTable: "endpoints",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "destinations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    endpoint_id = table.Column<Guid>(type: "uuid", nullable: false),
                    channel = table.Column<string>(type: "text", nullable: false),
                    config_json_enc = table.Column<byte[]>(type: "bytea", nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    consecutive_failures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    disabled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    disabled_reason = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_destinations", x => x.id);
                    table.CheckConstraint("ck_destinations_channel", "channel IN ('webhook','slack','discord','teams','telegram','googlechat','pagerduty','ntfy','pushover')");
                    table.ForeignKey(
                        name: "FK_destinations_endpoints_endpoint_id",
                        column: x => x.endpoint_id,
                        principalTable: "endpoints",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "endpoint_rules",
                columns: table => new
                {
                    endpoint_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    rule_text = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    rule_mode = table.Column<string>(type: "text", nullable: false, defaultValue: "ai_bool"),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_endpoint_rules", x => new { x.endpoint_id, x.version });
                    table.ForeignKey(
                        name: "FK_endpoint_rules_endpoints_endpoint_id",
                        column: x => x.endpoint_id,
                        principalTable: "endpoints",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "events",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    endpoint_id = table.Column<Guid>(type: "uuid", nullable: false),
                    idempotency_key = table.Column<string>(type: "text", nullable: true),
                    source_label = table.Column<string>(type: "text", nullable: false),
                    payload_truncated = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    rule_version = table.Column<int>(type: "integer", nullable: false),
                    ai_provider_used = table.Column<string>(type: "text", nullable: true),
                    score = table.Column<float>(type: "real", nullable: true),
                    route = table.Column<string>(type: "text", nullable: false),
                    decision_ms = table.Column<int>(type: "integer", nullable: true),
                    tokens_in = table.Column<int>(type: "integer", nullable: true),
                    feedback = table.Column<string>(type: "text", nullable: true),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_events", x => x.id);
                    table.CheckConstraint("ck_events_route", "route IN ('pending','forwarded','review','quarantined','unscored','held')");
                    table.CheckConstraint("ck_events_score", "score IS NULL OR (score >= 0.0 AND score <= 1.0)");
                    table.ForeignKey(
                        name: "FK_events_endpoints_endpoint_id",
                        column: x => x.endpoint_id,
                        principalTable: "endpoints",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("Npgsql:StorageParameter:autovacuum_vacuum_scale_factor", 0.01)
                .Annotation("Npgsql:StorageParameter:fillfactor", 80);

            migrationBuilder.CreateTable(
                name: "outbox_jobs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    delivery_id = table.Column<Guid>(type: "uuid", nullable: false),
                    job_type = table.Column<string>(type: "text", nullable: false),
                    endpoint_id = table.Column<Guid>(type: "uuid", nullable: true),
                    event_id = table.Column<Guid>(type: "uuid", nullable: true),
                    destination_id = table.Column<Guid>(type: "uuid", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false, defaultValue: "queued"),
                    attempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    max_attempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 5),
                    next_run_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    locked_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_error = table.Column<string>(type: "text", nullable: true),
                    last_http_code = table.Column<int>(type: "integer", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outbox_jobs", x => x.id);
                    table.CheckConstraint("ck_outbox_jobs_status", "status IN ('queued','processing','done','dlq')");
                    table.CheckConstraint("ck_outbox_jobs_type", "job_type IN ('score_event','deliver_notification','burst_digest','paddle_sync')");
                    table.ForeignKey(
                        name: "FK_outbox_jobs_destinations_destination_id",
                        column: x => x.destination_id,
                        principalTable: "destinations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_outbox_jobs_endpoints_endpoint_id",
                        column: x => x.endpoint_id,
                        principalTable: "endpoints",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_outbox_jobs_events_event_id",
                        column: x => x.event_id,
                        principalTable: "events",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_destinations_endpoint_id",
                table: "destinations",
                column: "endpoint_id");

            migrationBuilder.CreateIndex(
                name: "IX_endpoints_account_id",
                table: "endpoints",
                column: "account_id");

            migrationBuilder.CreateIndex(
                name: "IX_endpoints_feed_token_hash",
                table: "endpoints",
                column: "feed_token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_endpoints_ingest_token_hash",
                table: "endpoints",
                column: "ingest_token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_endpoints_manage_token_hash",
                table: "endpoints",
                column: "manage_token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_events_ep_route",
                table: "events",
                columns: new[] { "endpoint_id", "route", "received_at" },
                descending: new[] { false, false, true });

            migrationBuilder.CreateIndex(
                name: "ix_events_ep_time",
                table: "events",
                columns: new[] { "endpoint_id", "received_at" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ux_events_idem",
                table: "events",
                columns: new[] { "endpoint_id", "idempotency_key" },
                unique: true,
                filter: "idempotency_key IS NOT NULL AND idempotency_key <> ''");

            migrationBuilder.CreateIndex(
                name: "IX_NotificationLogs_BulkBatchId",
                table: "NotificationLogs",
                column: "BulkBatchId");

            migrationBuilder.CreateIndex(
                name: "IX_NotificationLogs_Channel_Success_SentAt",
                table: "NotificationLogs",
                columns: new[] { "Channel", "Success", "SentAt" });

            migrationBuilder.CreateIndex(
                name: "IX_NotificationLogs_SentAt",
                table: "NotificationLogs",
                column: "SentAt");

            migrationBuilder.CreateIndex(
                name: "IX_outbox_jobs_destination_id",
                table: "outbox_jobs",
                column: "destination_id");

            migrationBuilder.CreateIndex(
                name: "IX_outbox_jobs_endpoint_id",
                table: "outbox_jobs",
                column: "endpoint_id");

            migrationBuilder.CreateIndex(
                name: "ix_outbox_poll",
                table: "outbox_jobs",
                column: "next_run_at",
                filter: "status = 'queued'");

            migrationBuilder.CreateIndex(
                name: "ux_outbox_deliver",
                table: "outbox_jobs",
                columns: new[] { "event_id", "destination_id" },
                unique: true,
                filter: "job_type = 'deliver_notification'");

            migrationBuilder.CreateIndex(
                name: "ux_outbox_score",
                table: "outbox_jobs",
                column: "event_id",
                unique: true,
                filter: "job_type = 'score_event'");

            migrationBuilder.Sql("CREATE UNIQUE INDEX ux_accounts_email_lower ON accounts (lower(email));");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX IF EXISTS ux_accounts_email_lower;");

            migrationBuilder.DropTable(
                name: "account_usage_monthly");

            migrationBuilder.DropTable(
                name: "analytics_hourly");

            migrationBuilder.DropTable(
                name: "DataProtectionKeys");

            migrationBuilder.DropTable(
                name: "endpoint_rules");

            migrationBuilder.Sql("DROP TABLE IF EXISTS event_payloads CASCADE;");

            migrationBuilder.DropTable(
                name: "NotificationLogs");

            migrationBuilder.DropTable(
                name: "outbox_jobs");

            migrationBuilder.DropTable(
                name: "paddle_webhook_events");

            migrationBuilder.DropTable(
                name: "destinations");

            migrationBuilder.DropTable(
                name: "events");

            migrationBuilder.DropTable(
                name: "endpoints");

            migrationBuilder.DropTable(
                name: "accounts");
        }
    }
}
