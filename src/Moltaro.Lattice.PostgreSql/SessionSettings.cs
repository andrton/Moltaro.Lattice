namespace Moltaro.Lattice.PostgreSql;

// The settings every connection of a store makes beside PostgreSqlSession.Settings: those the provider's own reasoning
// assumes, pinned, and those that let the server notice a client whose network path dropped, defaults. A role's or a
// database's default is overridden. A value the connection string gives, which the server shows with the source
// client, is kept for a default and refused for a pinned setting it contradicts (docs/guide/hosting.md).
internal static class SessionSettings
{
    // As pg_settings shows each value. transaction_timeout exists from PostgreSQL 17 on; a setting the server lacks
    // is passed over. With the TCP defaults a dropped path ends the session in about 11 s: 5 s idle, then 3 probes
    // 2 s apart, and tcp_user_timeout ends a send unacknowledged for 10 s; well within the default
    // PersistenceRecoveryTimeout of 30 s.
    private static readonly (string Name, string Value, bool Pinned)[] Wanted =
    [
        ("default_transaction_isolation", "read committed", true),
        ("default_transaction_read_only", "off", true),
        ("idle_session_timeout", "0", true),
        ("idle_in_transaction_session_timeout", "0", true),
        ("statement_timeout", "0", true),
        ("transaction_timeout", "0", true),
        ("tcp_keepalives_idle", "5", false),
        ("tcp_keepalives_interval", "2", false),
        ("tcp_keepalives_count", "3", false),
        ("tcp_user_timeout", "10000", false),
    ];

    // Sets every wanted setting the connection string does not give, and returns a row for each pinned setting the
    // connection string contradicts: its name, the value given and the value pinned. One statement, sent with the
    // setup of the connection in its round trip.
    public static readonly string Apply = $"""
        SELECT v.name, s.setting, v.value
        FROM (VALUES {string.Join(", ", Wanted.Select(wanted => $"('{wanted.Name}', '{wanted.Value}', {(wanted.Pinned ? "true" : "false")})"))})
            AS v(name, value, pinned)
        JOIN pg_catalog.pg_settings AS s ON s.name = v.name
        WHERE CASE WHEN s.source = 'client' THEN v.pinned AND s.setting <> v.value
            ELSE pg_catalog.set_config(v.name, v.value, false) IS NULL END
        """;

    public static LatticeException Refusal(string name, string given, string pinned) => new(
        LatticeErrorEnum.InvalidConfiguration,
        $"The connection string sets {name} to '{given}', and the store requires '{pinned}'. Remove the setting from the connection string.");
}
