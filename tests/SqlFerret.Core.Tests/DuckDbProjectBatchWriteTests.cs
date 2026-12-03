// tests/SqlFerret.Core.Tests/DuckDbProjectBatchWriteTests.cs
using System.Diagnostics;
using SqlFerret.Core.Model;
using SqlFerret.Core.Storage;
using Xunit;

/// <summary>
/// InsertBatch écrit par lots (appender DuckDB, une seule mise à jour par signature distincte).
/// Ces tests figent ce que l'écriture ligne à ligne garantissait, pour que le changement de
/// méthode ne déplace aucune valeur : chaque colonne, chaque paramètre rattaché à la bonne
/// exécution, et la règle des dates de signature, qui suit l'ordre d'arrivée et non le temps.
/// </summary>
public class DuckDbProjectBatchWriteTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"sf_{Guid.NewGuid():N}.duckdb");

    public void Dispose()
    {
        foreach (var f in new[] { _path, _path + ".wal" })
            if (File.Exists(f)) File.Delete(f);
    }

    private static ExecutionEvent Event(DateTime at, string sql = "exec AppSchema.WidgetRecalc @WidgetId = 1") => new()
    {
        EventName = "rpc_completed",
        EventClass = EventClass.RpcCall,
        SqlTextRaw = sql,
        CapturedAt = at,
        XeFileName = "s_0.xel",
    };

    private static NormalizedQuery Signature(string hash, string sql = "exec appschema.widgetrecalc @widgetid = ?",
        string kind = "EXEC", string? table = "AppSchema.WidgetRecalc") =>
        new(sql, hash, kind, table, null, false);

    private static object? Scalar(DuckDbProject p, string sql)
    {
        using var c = p.Connection.CreateCommand();
        c.CommandText = sql;
        var v = c.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    [Fact]
    public void Every_execution_column_round_trips()
    {
        using var p = DuckDbProject.Open(_path);
        var run = p.BeginRun("logs/", 1, 100, "off");
        var at = new DateTime(2026, 3, 4, 5, 6, 7, 890);
        var ev = new ExecutionEvent
        {
            CapturedAt = at,
            EventName = "sql_statement_completed",
            EventClass = EventClass.Statement,
            ObjectName = "AppSchema.WidgetScaling",
            IsSystem = true,
            DatabaseName = "AppDb",
            LoginName = "app_login",
            ClientHostname = "app-host",
            ClientAppName = "SampleApp",
            SessionId = 77,
            DurationUs = 1_234_567,
            CpuTimeUs = 987_654,
            LogicalReads = 11,
            PhysicalReads = 22,
            Writes = 33,
            RowCount = 44,
            QueryHash = "0xAA",
            QueryPlanHash = "0xBB",
            SqlTextRaw = "update AppSchema.WidgetScaling set x = 1",
            XeFileName = "trace_0.xel",
            FileOffset = 4096,
        };

        p.InsertBatch(run, [new PreparedRow(ev, Signature("h1"), [])]);

        using var c = p.Connection.CreateCommand();
        c.CommandText = """
          SELECT execution_id, run_id, captured_at, event_name, event_class, object_name, is_system,
                 database_name, login_name, client_hostname, client_app_name, session_id, duration_us,
                 cpu_time_us, logical_reads, physical_reads, writes, row_count, query_hash,
                 query_plan_hash, sql_text_raw, normalized_hash, xe_file_name, file_offset
          FROM executions
          """;
        using var r = c.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal(1L, r.GetInt64(0));
        Assert.Equal(run, r.GetInt64(1));
        Assert.Equal(at, r.GetDateTime(2));
        Assert.Equal("sql_statement_completed", r.GetString(3));
        Assert.Equal("Statement", r.GetString(4));
        Assert.Equal("AppSchema.WidgetScaling", r.GetString(5));
        Assert.True(r.GetBoolean(6));
        Assert.Equal("AppDb", r.GetString(7));
        Assert.Equal("app_login", r.GetString(8));
        Assert.Equal("app-host", r.GetString(9));
        Assert.Equal("SampleApp", r.GetString(10));
        Assert.Equal(77, r.GetInt32(11));
        Assert.Equal(1_234_567L, r.GetInt64(12));
        Assert.Equal(987_654L, r.GetInt64(13));
        Assert.Equal(11L, r.GetInt64(14));
        Assert.Equal(22L, r.GetInt64(15));
        Assert.Equal(33L, r.GetInt64(16));
        Assert.Equal(44L, r.GetInt64(17));
        Assert.Equal("0xAA", r.GetString(18));
        Assert.Equal("0xBB", r.GetString(19));
        Assert.Equal("update AppSchema.WidgetScaling set x = 1", r.GetString(20));
        Assert.Equal("h1", r.GetString(21));
        Assert.Equal("trace_0.xel", r.GetString(22));
        Assert.Equal(4096L, r.GetInt64(23));
        Assert.False(r.Read());
    }

    [Fact]
    public void Absent_optional_values_are_stored_as_null()
    {
        using var p = DuckDbProject.Open(_path);
        var run = p.BeginRun("logs/", 1, 100, "off");

        p.InsertBatch(run, [new PreparedRow(Event(new DateTime(2026, 1, 1)), Signature("h1", table: null), [])]);

        foreach (var col in new[] { "object_name", "database_name", "login_name", "client_hostname",
                     "client_app_name", "session_id", "duration_us", "cpu_time_us", "logical_reads",
                     "physical_reads", "writes", "row_count", "query_hash", "query_plan_hash" })
            Assert.Null(Scalar(p, $"SELECT {col} FROM executions"));
        Assert.Null(Scalar(p, "SELECT primary_table FROM normalized_queries"));
        Assert.Null(Scalar(p, "SELECT target_object FROM normalized_queries"));
    }

    [Fact]
    public void Parameters_attach_to_their_own_execution_with_every_field()
    {
        using var p = DuckDbProject.Open(_path);
        var run = p.BeginRun("logs/", 1, 100, "off");
        var t = new DateTime(2026, 1, 1);
        var rows = new[]
        {
            new PreparedRow(Event(t), Signature("h1"),
                [new PreparedParameter(0, "@WidgetId", "rpc_parameter", "int", "1", false, false, 0.9)]),
            new PreparedRow(Event(t.AddSeconds(1)), Signature("h1"), []),
            new PreparedRow(Event(t.AddSeconds(2)), Signature("h2"),
            [
                new PreparedParameter(0, "@GadgetCode", "rpc_parameter", "nvarchar", "abc", true, true, 0.5),
                new PreparedParameter(1, null, "inline_literal", null, "42", false, false, 0.25),
            ]),
        };

        p.InsertBatch(run, rows);

        Assert.Equal(3L, Convert.ToInt64(Scalar(p, "SELECT count(*) FROM execution_parameters")));
        Assert.Equal("1", Scalar(p, "SELECT value_text FROM execution_parameters WHERE execution_id = 1"));
        Assert.Equal(0L, Convert.ToInt64(Scalar(p, "SELECT count(*) FROM execution_parameters WHERE execution_id = 2")));
        Assert.Equal(2L, Convert.ToInt64(Scalar(p, "SELECT count(*) FROM execution_parameters WHERE execution_id = 3")));

        using var c = p.Connection.CreateCommand();
        c.CommandText = """
          SELECT ordinal, name, source_kind, sql_type_guess, value_text, value_redacted, is_truncated,
                 parse_confidence
          FROM execution_parameters WHERE execution_id = 3 ORDER BY ordinal
          """;
        using var r = c.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal(0, r.GetInt32(0));
        Assert.Equal("@GadgetCode", r.GetString(1));
        Assert.Equal("rpc_parameter", r.GetString(2));
        Assert.Equal("nvarchar", r.GetString(3));
        Assert.Equal("abc", r.GetString(4));
        Assert.True(r.GetBoolean(5));
        Assert.True(r.GetBoolean(6));
        Assert.Equal(0.5, r.GetDouble(7));
        Assert.True(r.Read());
        Assert.True(r.IsDBNull(1));
        Assert.True(r.IsDBNull(3));
        Assert.Equal(0.25, r.GetDouble(7));
    }

    [Fact]
    public void Signature_dates_follow_arrival_order_within_a_batch()
    {
        using var p = DuckDbProject.Open(_path);
        var run = p.BeginRun("logs/", 1, 100, "off");
        var t = new DateTime(2026, 1, 1, 12, 0, 0);

        // Arrivée : 12:00:05, puis 12:00:01, puis 12:00:03. La règle d'origine prend la première
        // arrivée pour first_seen_at et la dernière arrivée pour last_seen_at, pas min et max.
        p.InsertBatch(run,
        [
            new PreparedRow(Event(t.AddSeconds(5)), Signature("h1", sql: "premier"), []),
            new PreparedRow(Event(t.AddSeconds(1)), Signature("h1", sql: "second"), []),
            new PreparedRow(Event(t.AddSeconds(3)), Signature("h1", sql: "troisieme"), []),
        ]);

        Assert.Equal(1L, Convert.ToInt64(Scalar(p, "SELECT count(*) FROM normalized_queries")));
        Assert.Equal(t.AddSeconds(5), Scalar(p, "SELECT first_seen_at FROM normalized_queries"));
        Assert.Equal(t.AddSeconds(3), Scalar(p, "SELECT last_seen_at FROM normalized_queries"));
        Assert.Equal("premier", Scalar(p, "SELECT normalized_sql FROM normalized_queries"));
    }

    [Fact]
    public void A_later_batch_moves_last_seen_and_keeps_the_rest_of_the_signature()
    {
        using var p = DuckDbProject.Open(_path);
        var run = p.BeginRun("logs/", 1, 100, "off");
        var t = new DateTime(2026, 1, 1, 12, 0, 0);

        p.InsertBatch(run, [new PreparedRow(Event(t), Signature("h1", sql: "origine", kind: "EXEC"), [])]);
        p.InsertBatch(run,
        [
            new PreparedRow(Event(t.AddMinutes(9)), Signature("h1", sql: "autre", kind: "SELECT"), []),
            new PreparedRow(Event(t.AddMinutes(2)), Signature("h2"), []),
            new PreparedRow(Event(t.AddMinutes(4)), Signature("h1", sql: "autre", kind: "SELECT"), []),
        ]);

        Assert.Equal(2L, Convert.ToInt64(Scalar(p, "SELECT count(*) FROM normalized_queries")));
        Assert.Equal(t, Scalar(p, "SELECT first_seen_at FROM normalized_queries WHERE normalized_hash = 'h1'"));
        Assert.Equal(t.AddMinutes(4), Scalar(p, "SELECT last_seen_at FROM normalized_queries WHERE normalized_hash = 'h1'"));
        Assert.Equal("origine", Scalar(p, "SELECT normalized_sql FROM normalized_queries WHERE normalized_hash = 'h1'"));
        Assert.Equal("EXEC", Scalar(p, "SELECT statement_kind FROM normalized_queries WHERE normalized_hash = 'h1'"));
        Assert.Equal(t.AddMinutes(2), Scalar(p, "SELECT first_seen_at FROM normalized_queries WHERE normalized_hash = 'h2'"));
    }

    [Fact]
    public void Execution_ids_continue_across_batches_and_reopened_projects()
    {
        var t = new DateTime(2026, 1, 1);
        using (var p = DuckDbProject.Open(_path))
        {
            var run = p.BeginRun("logs/", 1, 100, "off");
            p.InsertBatch(run, [new PreparedRow(Event(t), Signature("h1"), []), new PreparedRow(Event(t), Signature("h1"), [])]);
            p.InsertBatch(run, [new PreparedRow(Event(t), Signature("h1"), [])]);
        }
        using (var p = DuckDbProject.Open(_path))
        {
            var run = p.BeginRun("logs/", 1, 100, "off");
            p.InsertBatch(run, [new PreparedRow(Event(t), Signature("h1"),
                [new PreparedParameter(0, "@TenantId", "rpc_parameter", "int", "9", false, false, 1.0)])]);

            Assert.Equal("1,2,3,4", Scalar(p, "SELECT string_agg(execution_id::TEXT, ',' ORDER BY execution_id) FROM executions"));
            Assert.Equal(4L, Convert.ToInt64(Scalar(p, "SELECT execution_id FROM execution_parameters")));
        }
    }

    [Fact]
    public void An_empty_batch_writes_nothing()
    {
        using var p = DuckDbProject.Open(_path);
        var run = p.BeginRun("logs/", 1, 100, "off");

        p.InsertBatch(run, []);

        Assert.Equal(0L, Convert.ToInt64(Scalar(p, "SELECT count(*) FROM executions")));
    }

    /// <summary>
    /// Le débit qui a motivé l'écriture par lots : une trace d'upgrade de 160 Mo (121 423
    /// événements) prenait 22 min, soit environ 90 événements par seconde, avec un INSERT et un
    /// upsert de signature par événement. Le seuil laisse une marge large pour une machine de CI
    /// lente : ce test attrape un retour à l'écriture ligne à ligne, pas une régression de 20 %.
    /// </summary>
    [Fact]
    public void Twenty_thousand_rows_over_a_few_signatures_write_in_seconds()
    {
        using var p = DuckDbProject.Open(_path);
        var run = p.BeginRun("logs/", 1, 100, "off");
        var t = new DateTime(2026, 1, 1);
        var batch = Enumerable.Range(0, 5000)
            .Select(i => new PreparedRow(Event(t.AddMilliseconds(i)), Signature($"h{i % 7}"),
                [new PreparedParameter(0, "@WidgetId", "rpc_parameter", "int", i.ToString(), false, false, 0.9)]))
            .ToList();

        var sw = Stopwatch.StartNew();
        for (int b = 0; b < 4; b++) p.InsertBatch(run, batch);
        sw.Stop();

        Assert.Equal(20_000L, Convert.ToInt64(Scalar(p, "SELECT count(*) FROM executions")));
        Assert.Equal(20_000L, Convert.ToInt64(Scalar(p, "SELECT count(*) FROM execution_parameters")));
        Assert.Equal(7L, Convert.ToInt64(Scalar(p, "SELECT count(*) FROM normalized_queries")));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"20 000 lignes écrites en {sw.Elapsed.TotalSeconds:F1} s");
    }
}
