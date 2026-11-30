using Microsoft.Data.Sqlite;

namespace ZteTrafficMonitor.Data;

/// <summary>
/// Versioned schema migrations (PRAGMA user_version). Migrations only ever ADD structures:
/// historical data is never dropped by an application update.
/// </summary>
internal static class Schema
{
    public const int CurrentVersion = 1;

    private const string V1 = """
        CREATE TABLE IF NOT EXISTS settings (
            key         TEXT PRIMARY KEY,
            value       TEXT NOT NULL,
            updated_ms  INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS routers (
            id                INTEGER PRIMARY KEY AUTOINCREMENT,
            host              TEXT NOT NULL UNIQUE,
            model             TEXT,
            hardware_version  TEXT,
            software_version  TEXT,
            boot_version      TEXT,
            serial_hint       TEXT,
            ui_family         TEXT,
            first_seen_ms     INTEGER NOT NULL,
            last_seen_ms      INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS firmware_history (
            id                INTEGER PRIMARY KEY AUTOINCREMENT,
            router_id         INTEGER NOT NULL REFERENCES routers(id),
            hardware_version  TEXT NOT NULL DEFAULT '',
            software_version  TEXT NOT NULL DEFAULT '',
            boot_version      TEXT NOT NULL DEFAULT '',
            observed_ms       INTEGER NOT NULL,
            UNIQUE (router_id, hardware_version, software_version, boot_version)
        );

        CREATE TABLE IF NOT EXISTS capabilities (
            feature    TEXT PRIMARY KEY,
            title      TEXT,
            status     INTEGER NOT NULL,
            method     TEXT,
            evidence   TEXT,
            tested_ms  INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS devices (
            id               INTEGER PRIMARY KEY AUTOINCREMENT,
            mac              TEXT NOT NULL UNIQUE,
            custom_name      TEXT,
            host_name        TEXT,
            vendor           TEXT,
            router_type      TEXT,
            connection_type  INTEGER NOT NULL DEFAULT 0,
            interface_name   TEXT,
            randomized_mac   INTEGER NOT NULL DEFAULT 0,
            is_known         INTEGER NOT NULL DEFAULT 0,
            is_this_pc       INTEGER NOT NULL DEFAULT 0,
            online           INTEGER NOT NULL DEFAULT 0,
            first_seen_ms    INTEGER NOT NULL,
            last_seen_ms     INTEGER NOT NULL,
            last_ipv4        TEXT,
            last_ipv6        TEXT,
            quota_bytes      INTEGER,
            notes            TEXT
        );

        CREATE TABLE IF NOT EXISTS device_ip_history (
            id             INTEGER PRIMARY KEY AUTOINCREMENT,
            device_id      INTEGER NOT NULL REFERENCES devices(id),
            ip             TEXT NOT NULL,
            family         INTEGER NOT NULL,
            first_seen_ms  INTEGER NOT NULL,
            last_seen_ms   INTEGER NOT NULL,
            UNIQUE (device_id, ip)
        );
        CREATE INDEX IF NOT EXISTS ix_ip_history_ip ON device_ip_history(ip);

        CREATE TABLE IF NOT EXISTS device_sessions (
            id               INTEGER PRIMARY KEY AUTOINCREMENT,
            device_id        INTEGER NOT NULL REFERENCES devices(id),
            connected_ms     INTEGER NOT NULL,
            disconnected_ms  INTEGER,
            connection_type  INTEGER NOT NULL DEFAULT 0,
            ipv4             TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_sessions_device ON device_sessions(device_id, connected_ms);

        CREATE TABLE IF NOT EXISTS counter_sources (
            id              INTEGER PRIMARY KEY AUTOINCREMENT,
            source_key      TEXT NOT NULL UNIQUE,
            kind            INTEGER NOT NULL,
            display_name    TEXT,
            counter_bits    INTEGER NOT NULL DEFAULT 64,
            device_id       INTEGER REFERENCES devices(id),
            created_ms      INTEGER NOT NULL,
            last_sample_ms  INTEGER
        );
        CREATE INDEX IF NOT EXISTS ix_sources_device ON counter_sources(device_id);

        CREATE TABLE IF NOT EXISTS counter_samples (
            id               INTEGER PRIMARY KEY AUTOINCREMENT,
            source_id        INTEGER NOT NULL REFERENCES counter_sources(id),
            ts_ms            INTEGER NOT NULL,
            down_raw         INTEGER,
            up_raw           INTEGER,
            session_s        INTEGER,
            router_uptime_s  INTEGER,
            epoch            INTEGER NOT NULL DEFAULT 0,
            UNIQUE (source_id, ts_ms)
        );
        CREATE INDEX IF NOT EXISTS ix_samples_ts ON counter_samples(ts_ms);

        CREATE TABLE IF NOT EXISTS traffic_intervals (
            id          INTEGER PRIMARY KEY AUTOINCREMENT,
            source_id   INTEGER NOT NULL REFERENCES counter_sources(id),
            start_ms    INTEGER NOT NULL,
            end_ms      INTEGER NOT NULL,
            down_bytes  INTEGER NOT NULL,
            up_bytes    INTEGER NOT NULL,
            quality     INTEGER NOT NULL,
            note        TEXT,
            UNIQUE (source_id, start_ms),
            CHECK (down_bytes >= 0 AND up_bytes >= 0 AND end_ms >= start_ms)
        );
        CREATE INDEX IF NOT EXISTS ix_intervals_source_end ON traffic_intervals(source_id, end_ms);

        CREATE TABLE IF NOT EXISTS monitoring_gaps (
            id         INTEGER PRIMARY KEY AUTOINCREMENT,
            source_id  INTEGER NOT NULL REFERENCES counter_sources(id),
            start_ms   INTEGER NOT NULL,
            end_ms     INTEGER NOT NULL,
            reason     TEXT NOT NULL,
            recovered  INTEGER NOT NULL DEFAULT 0,
            UNIQUE (source_id, start_ms, recovered)
        );
        CREATE INDEX IF NOT EXISTS ix_gaps_range ON monitoring_gaps(source_id, end_ms);

        CREATE TABLE IF NOT EXISTS usage_daily (
            day         TEXT NOT NULL,
            source_id   INTEGER NOT NULL REFERENCES counter_sources(id),
            quality     INTEGER NOT NULL,
            down_bytes  INTEGER NOT NULL DEFAULT 0,
            up_bytes    INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (day, source_id, quality)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_daily_source ON usage_daily(source_id, day);

        CREATE TABLE IF NOT EXISTS usage_hourly (
            hour        TEXT NOT NULL,
            source_id   INTEGER NOT NULL REFERENCES counter_sources(id),
            quality     INTEGER NOT NULL,
            down_bytes  INTEGER NOT NULL DEFAULT 0,
            up_bytes    INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (hour, source_id, quality)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_hourly_source ON usage_hourly(source_id, hour);

        CREATE TABLE IF NOT EXISTS billing_cycles (
            id            INTEGER PRIMARY KEY AUTOINCREMENT,
            start_day     TEXT NOT NULL UNIQUE,
            end_day       TEXT NOT NULL,
            quota_bytes   INTEGER NOT NULL,
            count_upload  INTEGER NOT NULL,
            created_ms    INTEGER NOT NULL,
            closed_ms     INTEGER
        );

        CREATE TABLE IF NOT EXISTS monthly_summaries (
            cycle_id         INTEGER PRIMARY KEY REFERENCES billing_cycles(id),
            down_bytes       INTEGER NOT NULL,
            up_bytes         INTEGER NOT NULL,
            measured_bytes   INTEGER NOT NULL,
            recovered_bytes  INTEGER NOT NULL,
            estimated_bytes  INTEGER NOT NULL,
            missing_seconds  INTEGER NOT NULL,
            computed_ms      INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS alerts (
            id            INTEGER PRIMARY KEY AUTOINCREMENT,
            created_ms    INTEGER NOT NULL,
            kind          TEXT NOT NULL,
            severity      INTEGER NOT NULL,
            title         TEXT NOT NULL,
            message       TEXT NOT NULL,
            dedup_key     TEXT NOT NULL UNIQUE,
            acknowledged  INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS ix_alerts_created ON alerts(created_ms);

        CREATE TABLE IF NOT EXISTS monitoring_events (
            id      INTEGER PRIMARY KEY AUTOINCREMENT,
            ts_ms   INTEGER NOT NULL,
            kind    TEXT NOT NULL,
            detail  TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_events_ts ON monitoring_events(ts_ms);

        CREATE TABLE IF NOT EXISTS app_logs (
            id        INTEGER PRIMARY KEY AUTOINCREMENT,
            ts_ms     INTEGER NOT NULL,
            level     TEXT NOT NULL,
            category  TEXT,
            message   TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_logs_ts ON app_logs(ts_ms);

        CREATE TABLE IF NOT EXISTS collector_lease (
            id            INTEGER PRIMARY KEY CHECK (id = 1),
            owner         TEXT NOT NULL,
            heartbeat_ms  INTEGER NOT NULL
        );
        """;

    public static void Apply(SqliteConnection connection, long nowMs)
    {
        var version = (int)Sql.ScalarLong(connection, null, "PRAGMA user_version");
        if (version > CurrentVersion)
        {
            throw new InvalidOperationException(
                $"The database schema version ({version}) is newer than this application supports ({CurrentVersion}). Update the application.");
        }

        if (version < 1)
        {
            using var tx = connection.BeginTransaction();
            Sql.Exec(connection, tx, V1);
            Sql.Exec(connection, tx, "PRAGMA user_version = 1");
            tx.Commit();
        }

        // Seed the logical accounting source (idempotent).
        Sql.Exec(connection, null,
            "INSERT OR IGNORE INTO counter_sources(source_key, kind, display_name, counter_bits, created_ms) VALUES ($p0, $p1, $p2, 64, $p3)",
            Core.AppInfo.WanTotalSourceKey, (int)Core.CounterKind.Wan, "Internet total (accounted)", nowMs);
    }
}
