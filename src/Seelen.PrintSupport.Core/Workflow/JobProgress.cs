namespace Seelen.PrintSupport.Core.Workflow;

/// <summary>Processing stages between print submission and the document details / save prompt.</summary>
public enum ProgressStage
{
    Receiving,
    Converting,
    Ocr,
    Archiving,
    Metadata,
}

/// <summary>
/// Honest progress snapshot for one job. Contains only <see cref="JobId"/> (never title, file name, or user paths).
/// <see cref="Fraction"/> is non-null only when a real measurement exists (bytes or pages).
/// </summary>
public sealed record JobProgress(
    string JobId,
    ProgressStage Stage,
    int StageIndex,
    int StageCount,
    double? Fraction,
    bool Final);
