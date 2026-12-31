# Blocking analysis: improvements to make

Written on 2026-12-31 after using 0.5.2 on a real capture: 171,070 `blocked_process_report` events from three instances. No client data here.

## Import speed

| Capture | Events | `import` 0.5.2 | XELite reader writing NDJSON |
|---|---|---|---|
| A | 91,108 | stopped after 6 min 29 s, not finished | 7.8 s |
| B | 40,179 | stopped after 3 min 59 s, not finished | 5.0 s |
| C | 39,783 | stopped after 1 min 28 s, not finished | 5.0 s |

The three imports overlapped, so these are not clean benchmarks, but the order of magnitude is clear.

The batch work of 0.5.1 covers executions only. `DuckDbProject.InsertBlockingBatch` still runs one `INSERT` per report, one per process, and one upsert into `normalized_queries` per normalized input buffer. To do:

- write `blocking_reports` and `blocking_processes` through the DuckDB appender, as `executions` already does;
- reduce signatures in memory per batch before the upsert, with the existing `signature_stage` path;
- check `InsertDeadlockBatch`, which has the same shape;
- add a test on a large synthetic batch.

## Waits instead of reports

The engine emits a report every threshold interval while a wait lasts. The digest counts reports, so one long wait looks like thousands of incidents, and percentiles of `wait_time_us` are biased toward long waits.

- Build a waits table or view: session, ecid, transaction id, wait resource, new wait when the wait time goes down. Keep the maximum wait time.
- Rank on total wait time, and show the number of waits next to the number of reports.
- Fix the example in `blocking.md` that sums `wait_time_us` over reports: it counts the same wait many times.

## Columns to store

The parser drops fields the analysis needed. Add for both processes: `xactid`, `lastbatchstarted`, `lastbatchcompleted`, `lasttranstarted`, `transactionname`, `currentdbname`, `lockTimeout`, and the execution stack (sql handle and offsets).

## Digest

- Head blockers: rank by the transaction at the head of the chain. Today a victim that blocks others ranks as a top blocker.
- Blocker state: show `sleeping` with an open transaction and its idle time. In this capture it explained 94% of the attributed wait time, and the digest does not mention it.
- Chains: one line per monitor loop floods the output (a digest covering 4,621 reports weighed 138 KB). Group by head blocker and transaction.
- Coverage: list the gaps in the capture.
- Read share: percentage of the wait time where the blocked side requests a shared lock, to support or rule out RCSI. `blocking.md` suggests RCSI from the isolation level alone, which would have been wrong here.
- Top objects: empty when every wait is a `KEY`. Fall back to the hobt id.

## Interruption

An import stopped by `kill` leaves a project that `export-blocking` reads without a warning, although it holds only part of the capture. Mark a run as incomplete until it ends, and say so in every export.

## Overlap with ShareLock

ShareLock is specified for live detection. The wait and incident definitions should be the same in both tools: see `docs/notes/field-notes-blocked-process-reports.md` in the ShareLock repository.
