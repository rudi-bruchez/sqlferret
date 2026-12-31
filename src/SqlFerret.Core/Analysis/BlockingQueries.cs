// src/SqlFerret.Core/Analysis/BlockingQueries.cs
using DuckDB.NET.Data;
using SqlFerret.Core.Model;

namespace SqlFerret.Core.Analysis;

/// <summary>
/// Toutes les lectures se restreignent aux rapports declenches par seuil.
/// <para><c>blocking_reports.source</c> distingue un <c>blocked_process_report</c>, declenche quand
/// un blocage depasse le seuil, d'un instantane extrait d'un cycle sp_server_diagnostics pris a
/// cadence fixe. Les compter ensemble ferait qu'un blocage durable serait compte une fois par le
/// premier mecanisme et autant de fois qu'il y a eu de cycles par le second : tout classement par
/// <c>count(*)</c> favoriserait silencieusement la source qui echantillonne le plus.</para>
/// <para>Le predicat s'ecrit toujours <c>coalesce(source,'event')</c> : NULL designe une ligne
/// anterieure a la migration, et un <c>source = 'event'</c> nu les perdrait toutes.</para>
/// </summary>
public class BlockingQueries(DuckDBConnection conn)
{
    /// <summary>Jointure a poser sur toute lecture de <c>blocking_processes</c>, qui ne porte pas
    /// la colonne <c>source</c>.</summary>
    private const string EventOnly =
        "JOIN blocking_reports r ON r.report_id = bp.report_id AND coalesce(r.source, 'event') = 'event'";

    public BlockingOverview Overview()
    {
        using var c = conn.CreateCommand();
        c.CommandText = """
          SELECT (SELECT count(*) FROM blocking_reports r WHERE coalesce(r.source,'event')='event'),
                 (SELECT count(*) FROM deadlock_reports),
                 (SELECT min(captured_at) FROM blocking_reports r WHERE coalesce(r.source,'event')='event'),
                 (SELECT max(captured_at) FROM blocking_reports r WHERE coalesce(r.source,'event')='event')
          """;
        using var r = c.ExecuteReader(); r.Read();
        return new BlockingOverview(r.GetInt64(0), r.GetInt64(1),
            r.IsDBNull(2) ? null : r.GetDateTime(2), r.IsDBNull(3) ? null : r.GetDateTime(3));
    }

    public IReadOnlyList<LocalityStat> Locality()
    {
        using var c = conn.CreateCommand();
        c.CommandText = """
          SELECT bp.wait_resource_type, count(*) AS cnt,
                 100.0 * count(*) / NULLIF(sum(count(*)) OVER (), 0) AS pct
          FROM blocking_processes bp
          JOIN blocking_reports r ON r.report_id = bp.report_id
          WHERE bp.role='blocked' AND coalesce(r.source,'event')='event'
          GROUP BY bp.wait_resource_type ORDER BY cnt DESC
          """;
        using var r = c.ExecuteReader();
        var list = new List<LocalityStat>();
        while (r.Read()) list.Add(new LocalityStat(r.GetString(0), r.GetInt64(1), r.GetDouble(2)));
        return list;
    }

    public IReadOnlyList<ContentionStat> TopObjects(int limit)
        => CountBy($"SELECT CAST(bp.object_id AS TEXT), count(*) FROM blocking_processes bp {EventOnly} WHERE bp.role='blocked' AND bp.object_id IS NOT NULL GROUP BY bp.object_id ORDER BY 2 DESC LIMIT {limit}");

    public IReadOnlyList<ContentionStat> LockModes()
        => CountBy($"SELECT COALESCE(bp.lock_mode,'(none)'), count(*) FROM blocking_processes bp {EventOnly} WHERE bp.role='blocked' GROUP BY 1 ORDER BY 2 DESC");

    public IReadOnlyList<ContentionStat> IsolationLevels()
        => CountBy($"SELECT COALESCE(bp.isolation_level,'(none)'), count(*) FROM blocking_processes bp {EventOnly} WHERE bp.role='blocked' GROUP BY 1 ORDER BY 2 DESC");

    public IReadOnlyList<BlockingStat> TopBlockers(int limit) => Top(ProcessRole.Blocking, limit);
    public IReadOnlyList<BlockingStat> TopBlocked(int limit) => Top(ProcessRole.Blocked, limit);

    private enum ProcessRole { Blocked, Blocking }

    private IReadOnlyList<BlockingStat> Top(ProcessRole role, int limit)
    {
        // Map the enum to a compile-time constant — no arbitrary string can reach the SQL.
        string roleStr = role switch
        {
            ProcessRole.Blocked => "blocked",
            ProcessRole.Blocking => "blocking",
            _ => throw new ArgumentOutOfRangeException(nameof(role))
        };
        using var c = conn.CreateCommand();
        c.CommandText = $"""
          {Waits}
          SELECT bp.inputbuf_fingerprint,
                 COALESCE(nq.normalized_sql, bp.inputbuf, '(none)') AS sql,
                 count(*) AS cnt, COALESCE(sum(rep.added_us), 0)::BIGINT AS wait_us
          FROM blocking_processes bp
          {EventOnly}
          LEFT JOIN rep ON rep.report_id = bp.report_id
          LEFT JOIN normalized_queries nq ON nq.normalized_hash = bp.inputbuf_fingerprint
          WHERE bp.role = '{roleStr}' AND bp.inputbuf_fingerprint IS NOT NULL
          GROUP BY bp.inputbuf_fingerprint, sql ORDER BY wait_us DESC, cnt DESC LIMIT {limit}
          """;
        using var r = c.ExecuteReader();
        var list = new List<BlockingStat>();
        while (r.Read()) list.Add(new BlockingStat(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3)));
        return list;
    }

    /// <summary>
    /// <c>rep</c> : un rapport par ligne, avec l'attente ajoutee depuis le rapport precedent de la
    /// meme attente. Le moteur reemet un rapport a chaque passage du moniteur tant que l'attente
    /// dure ; sommer <c>wait_time_us</c> la compterait donc autant de fois. Une attente est une
    /// session, une transaction et une ressource, et recommence quand le temps redescend.
    /// <c>head</c> : la tete de chaine de chaque victime dans sa boucle. UNION sans profondeur
    /// termine sur un cycle, qui n'a pas de tete.
    /// </summary>
    private const string Waits = """
        WITH RECURSIVE base AS (
          SELECT r.report_id, r.captured_at, r.monitor_loop AS loop, b.spid, b.wait_time_us, b.lock_mode,
                 k.spid AS blocker, k.transaction_id, k.status, k.trancount, k.last_batch_completed,
                 k.database_name, k.client_app, k.host_name, k.login_name, k.inputbuf, k.inputbuf_fingerprint,
                 lag(b.wait_time_us) OVER w AS prev,
                 concat_ws('/', b.spid, b.ecid, b.transaction_id, b.wait_resource_raw) AS wait_key
          FROM blocking_reports r
          JOIN blocking_processes b ON b.report_id = r.report_id AND b.role = 'blocked'
          JOIN blocking_processes k ON k.report_id = r.report_id AND k.role = 'blocking'
          WHERE coalesce(r.source, 'event') = 'event' AND b.wait_time_us IS NOT NULL
          WINDOW w AS (PARTITION BY b.spid, b.ecid, b.transaction_id, b.wait_resource_raw
                       ORDER BY r.captured_at, r.report_id)
        ),
        rep AS (
          SELECT *, prev IS NULL OR wait_time_us < prev AS is_new,
                 CASE WHEN prev IS NULL OR wait_time_us < prev THEN wait_time_us
                      ELSE wait_time_us - prev END AS added_us
          FROM base
        ),
        edges AS (SELECT DISTINCT loop, spid, blocker FROM base WHERE spid <> blocker),
        walk(loop, spid, cur) AS (
          SELECT loop, spid, blocker FROM edges
          UNION
          SELECT w.loop, w.spid, e.blocker FROM walk w
          JOIN edges e ON e.loop IS NOT DISTINCT FROM w.loop AND e.spid = w.cur
        ),
        head AS (
          SELECT w.loop, w.spid, min(w.cur) AS head FROM walk w
          WHERE NOT EXISTS (SELECT 1 FROM edges e
                            WHERE e.loop IS NOT DISTINCT FROM w.loop AND e.spid = w.cur)
          GROUP BY ALL
        ),
        -- L'etat de la tete vient d'un rapport de la meme boucle ou elle bloque directement.
        state AS (SELECT DISTINCT ON (loop, blocker) * FROM base ORDER BY loop, blocker, report_id),
        attributed AS (
          SELECT rep.captured_at, rep.spid AS victim, rep.added_us, h.head, s.transaction_id,
                 s.last_batch_completed, s.database_name, s.client_app, s.host_name, s.login_name,
                 s.inputbuf, s.inputbuf_fingerprint,
                 coalesce(s.status = 'sleeping' AND s.trancount > 0, false) AS idle
          FROM rep
          JOIN head h ON h.loop IS NOT DISTINCT FROM rep.loop AND h.spid = rep.spid
          JOIN state s ON s.loop IS NOT DISTINCT FROM rep.loop AND s.blocker = h.head
        )
        """;

    public WaitTimeDist WaitTimes()
    {
        using var c = conn.CreateCommand();
        c.CommandText = Waits + """
          , numbered AS (
            SELECT *, sum(is_new::INT) OVER (PARTITION BY wait_key ORDER BY captured_at, report_id) AS n FROM rep
          ),
          one AS (SELECT max(wait_time_us) AS us, any_value(lock_mode) AS mode FROM numbered GROUP BY wait_key, n)
          SELECT COALESCE(quantile_cont(us, 0.5), 0)::BIGINT, COALESCE(quantile_cont(us, 0.95), 0)::BIGINT,
                 COALESCE(max(us), 0)::BIGINT, count(*), COALESCE(sum(us), 0)::BIGINT,
                 COALESCE(sum(us) FILTER (mode IN ('S', 'IS')), 0)::BIGINT,
                 (SELECT COALESCE(sum(added_us), 0)::BIGINT FROM attributed WHERE idle)
          FROM one
          """;
        using var r = c.ExecuteReader(); r.Read();
        return new WaitTimeDist(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3),
            r.GetInt64(4), r.GetInt64(5), r.GetInt64(6));
    }

    /// <summary>Les transactions en tete de chaine, classees par l'attente qu'elles causent.</summary>
    public IReadOnlyList<HeadBlockerStat> HeadBlockers(int limit)
    {
        using var c = conn.CreateCommand();
        // L'inactivite se mesure entre deux rapports qui voient le meme dernier lot : comparer
        // last_batch_completed a captured_at demanderait le fuseau du serveur, absent du rapport.
        c.CommandText = Waits + """
          , idle AS (
            SELECT head, transaction_id, max(span) AS us FROM (
              SELECT head, transaction_id, epoch_us(max(captured_at)) - epoch_us(min(captured_at)) AS span
              FROM attributed WHERE idle AND last_batch_completed IS NOT NULL
              GROUP BY head, transaction_id, last_batch_completed)
            GROUP BY ALL
          ),
          top AS (
            SELECT head, transaction_id, any_value(database_name) AS db, any_value(client_app) AS app,
                   any_value(host_name) AS host, any_value(login_name) AS login,
                   min(captured_at) AS first_at, max(captured_at) AS last_at, sum(added_us)::BIGINT AS wait_us,
                   count(DISTINCT victim) AS victims, 100.0 * avg(idle::INT) AS idle_pct,
                   arg_max(inputbuf_fingerprint, captured_at) AS fp, arg_max(inputbuf, captured_at) AS buf
            FROM attributed GROUP BY head, transaction_id
            ORDER BY wait_us DESC, first_at LIMIT $l
          )
          SELECT t.head, t.transaction_id, t.db, t.app, t.host, t.login, t.first_at, t.last_at, t.wait_us,
                 t.victims, t.idle_pct, i.us, COALESCE(nq.normalized_sql, t.buf)
          FROM top t
          LEFT JOIN idle i ON i.head = t.head AND i.transaction_id IS NOT DISTINCT FROM t.transaction_id
          LEFT JOIN normalized_queries nq ON nq.normalized_hash = t.fp
          ORDER BY t.wait_us DESC, t.first_at
          """;
        Add(c, "$l", limit);
        using var r = c.ExecuteReader();
        var list = new List<HeadBlockerStat>();
        while (r.Read())
            list.Add(new HeadBlockerStat(r.GetInt32(0), r.IsDBNull(1) ? null : r.GetInt64(1), Text(r, 2),
                Text(r, 3), Text(r, 4), Text(r, 5), r.GetDateTime(6), r.GetDateTime(7), r.GetInt64(8),
                r.GetInt64(9), r.GetDouble(10), r.IsDBNull(11) ? null : r.GetInt64(11), Text(r, 12)));
        return list;
    }

    private static string? Text(System.Data.Common.DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private const string ChainsSql = """
        WITH RECURSIVE edges AS (
          SELECT coalesce(r.source, 'event') AS src, r.monitor_loop AS loop,
                 b.spid AS blocked_spid, k.spid AS blocking_spid
          FROM blocking_reports r
          JOIN blocking_processes b ON b.report_id=r.report_id AND b.role='blocked'
          JOIN blocking_processes k ON k.report_id=r.report_id AND k.role='blocking'
          WHERE coalesce(r.source, 'event') = 'event'
        ),
        heads AS (
          SELECT DISTINCT src, loop, blocking_spid AS spid FROM edges e
          WHERE NOT EXISTS (SELECT 1 FROM edges x
                            WHERE x.src=e.src AND x.loop IS NOT DISTINCT FROM e.loop
                              AND x.blocked_spid=e.blocking_spid)
        ),
        walk AS (
          SELECT src, loop, spid AS head, spid AS cur, 1 AS depth FROM heads
          UNION ALL
          SELECT w.src, w.loop, w.head, e.blocked_spid, w.depth+1
          FROM walk w JOIN edges e
            ON e.src=w.src AND e.loop IS NOT DISTINCT FROM w.loop AND e.blocking_spid=w.cur
          WHERE w.depth < 64
        )
        SELECT loop, max(depth) AS depth, head,
               (SELECT count(*) FROM edges e
                 WHERE e.src=walk.src AND e.loop IS NOT DISTINCT FROM walk.loop) AS edges
        FROM walk GROUP BY src, loop, head
        """;

    /// <summary>Nombre de chaines par profondeur. Le digest imprimait une ligne par boucle du
    /// moniteur, soit des milliers pour une seule attente longue.</summary>
    public IReadOnlyList<ContentionStat> ChainDepths()
        => CountBy($"SELECT depth::TEXT, count(*) FROM ({ChainsSql}) GROUP BY depth ORDER BY depth");

    public IReadOnlyList<ChainStat> Chains()
    {
        // La CTE se cle sur (source, monitor_loop).
        //
        // Surtout PAS sur report_id : SQL Server emet un rapport par processus BLOQUE, et
        // InsertBlockingBatch ecrit exactement un `blocked` et un `blocking` par rapport. Se cler
        // sur report_id donne donc une arete par groupe, toujours, et plafonne la profondeur a 2 —
        // ce qui supprime la reconstruction de chaine, qui est la raison d'etre de cette requete.
        // Une chaine 83 -> 72 -> 61 arrive comme deux rapports partageant leur monitor_loop, et
        // c'est precisement a cela que monitor_loop sert.
        //
        // `source` entre dans la cle parce que les deux mecanismes numerotent leurs boucles dans
        // le meme espace d'entiers sans aucun rapport entre eux ; le WHERE ci-dessous restreint en
        // plus aux rapports declenches par seuil.
        //
        // Reste un risque assume, anterieur a ce chantier : deux incidents sans rapport, eloignes
        // dans le temps, peuvent partager une valeur de monitor_loop et se voir relies. C'est le
        // seul groupement que la source nous donne.
        using var c = conn.CreateCommand();
        c.CommandText = ChainsSql + " ORDER BY depth DESC";
        using var r = c.ExecuteReader();
        var list = new List<ChainStat>();
        while (r.Read())
            list.Add(new ChainStat(r.IsDBNull(0) ? null : r.GetInt32(0), (int)r.GetInt64(1),
                r.IsDBNull(2) ? null : r.GetInt32(2), r.GetInt64(3)));
        return list;
    }

    public IReadOnlyList<BlockingReport> SampleReports(string fingerprint, int limit)
    {
        using var c = conn.CreateCommand();
        c.CommandText = """
          SELECT r.report_id, r.captured_at, r.monitor_loop, r.database_id
          FROM blocking_reports r
          JOIN blocking_processes bp ON bp.report_id=r.report_id AND bp.role='blocking'
          WHERE bp.inputbuf_fingerprint = $fp AND coalesce(r.source, 'event') = 'event'
          ORDER BY r.captured_at LIMIT $l
          """;
        Add(c, "$fp", fingerprint); Add(c, "$l", limit);
        var ids = new List<(long id, DateTime ts, int? loop, int? db)>();
        using (var r = c.ExecuteReader())
            while (r.Read()) ids.Add((r.GetInt64(0), r.GetDateTime(1), r.IsDBNull(2) ? null : r.GetInt32(2), r.IsDBNull(3) ? null : r.GetInt32(3)));
        var list = new List<BlockingReport>();
        foreach (var (id, ts, loop, db) in ids)
            list.Add(new BlockingReport(ts, loop, db, LoadProc(id, "blocked"), LoadProc(id, "blocking")));
        return list;
    }

    private BlockingProcess LoadProc(long reportId, string role)
    {
        using var c = conn.CreateCommand();
        c.CommandText = """
          SELECT spid, ecid, status, wait_resource_raw, wait_resource_type, object_id, hobt_id,
                 wait_time_us, lock_mode, isolation_level, trancount, client_app, host_name, login_name,
                 inputbuf, inputbuf_fingerprint
          FROM blocking_processes WHERE report_id=$id AND role=$role
          """;
        Add(c, "$id", reportId); Add(c, "$role", role);
        using var r = c.ExecuteReader();
        if (!r.Read()) return new BlockingProcess(null, null, null, null, WaitResourceType.Other, null, null, null, null, null, null, null, null, null, null, null);
        return new BlockingProcess(
            r.IsDBNull(0) ? null : r.GetInt32(0), r.IsDBNull(1) ? null : r.GetInt32(1), r.IsDBNull(2) ? null : r.GetString(2),
            r.IsDBNull(3) ? null : r.GetString(3), Enum.Parse<WaitResourceType>(r.GetString(4)),
            r.IsDBNull(5) ? null : r.GetInt64(5), r.IsDBNull(6) ? null : r.GetInt64(6), r.IsDBNull(7) ? null : r.GetInt64(7),
            r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9), r.IsDBNull(10) ? null : r.GetInt32(10),
            r.IsDBNull(11) ? null : r.GetString(11), r.IsDBNull(12) ? null : r.GetString(12), r.IsDBNull(13) ? null : r.GetString(13),
            r.IsDBNull(14) ? null : r.GetString(14), r.IsDBNull(15) ? null : r.GetString(15));
    }

    private IReadOnlyList<ContentionStat> CountBy(string sql)
    {
        using var c = conn.CreateCommand(); c.CommandText = sql;
        using var r = c.ExecuteReader();
        var list = new List<ContentionStat>();
        while (r.Read()) list.Add(new ContentionStat(r.IsDBNull(0) ? "(none)" : r.GetString(0), r.GetInt64(1)));
        return list;
    }

    private static void Add(System.Data.IDbCommand c, string name, object? value)
    {
        var p = c.CreateParameter(); p.ParameterName = name.TrimStart('$'); p.Value = value ?? DBNull.Value; c.Parameters.Add(p);
    }
}
