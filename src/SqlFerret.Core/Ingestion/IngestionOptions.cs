// src/SqlFerret.Core/Ingestion/IngestionOptions.cs
using SqlFerret.Core.Filtering;
using SqlFerret.Core.Normalization;
using SqlFerret.Core.Parameters;

namespace SqlFerret.Core.Ingestion;

/// <param name="NormalizeParallelism">Workers that normalize a batch of statements. 0, the
/// default, means one per logical processor; 1 normalizes on the ingest thread alone. The
/// rows written do not depend on it: a batch is normalized in parallel, then written in
/// arrival order.</param>
public record IngestionOptions(RedactionMode Redaction, IReadOnlyList<FilterRule> Filters,
    int BatchSize = 5000, string? PlanProfileDir = null,
    SqlTextSanitization SqlText = SqlTextSanitization.Raw,
    int NormalizeParallelism = 0);
