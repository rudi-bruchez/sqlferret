# Blocking analysis: improvements to make

Written on 2026-12-31 after using 0.5.2 on a real capture: 171,070 `blocked_process_report` events from three instances. No client data here.

## Import speed

| Capture | Events | `import` 0.5.2 | XELite reader writing NDJSON |
|---|---|---|---|
| A | 91,108 | stopped after 6 min 29 s, not finished | 7.8 s |
| B | 40,179 | stopped after 3 min 59 s, not finished | 5.0 s |
| C | 39,783 | stopped after 1 min 28 s, not finished | 5.0 s |

The three imports overlapped, so these are not clean benchmarks, but the order of magnitude is clear.

Done in 0.5.3. The cause was one transaction per report: `IngestionService` called
`InsertBlockingBatch` with a single report each time, and every input buffer was parsed again
without the cache. Reports are now buffered and written through the appender. Run alone,
capture A took 29 min 22 s with 0.5.2 and takes 17 s now, and a single file of 1,410 reports went from 21.1 s to 1.0 s with identical table contents.

`InsertDeadlockBatch` had the same shape, one transaction per deadlock, and was fixed the same way.

## Waits and head blockers

Done in 0.6.0: waits instead of reports, ranking by wait time, head blockers with their state and observed idle time, share of the wait time on shared locks, chain depths instead of one line per monitor pass, and the `transaction_id`, `last_batch_completed` and `database_name` columns. On the three captures, the digest gives the same totals as an analysis made separately from the raw XML.

## Still open

- Coverage: list the gaps in the capture.
- Top objects: empty when every wait is a `KEY`. Fall back to the hobt id.
- Columns not stored: `lasttranstarted`, `transactionname`, `lockTimeout`, and the execution stack (sql handle and offsets).
- `deadlock_reports.victim_spids` is always empty: the parser does not resolve the victim's process id to its spid.

## Interruption

An import stopped by `kill` leaves a project that `export-blocking` reads without a warning, although it holds only part of the capture. Mark a run as incomplete until it ends, and say so in every export.

## Overlap with ShareLock

ShareLock is specified for live detection. The wait and incident definitions should be the same in both tools: see `docs/notes/field-notes-blocked-process-reports.md` in the ShareLock repository.
