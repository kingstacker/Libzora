using Libzora.Core;

namespace Libzora.Infrastructure;

public enum KindleProgressChoice { Skip, UseKindle, UseComputer }

public sealed record KindleReadingChange(Guid BookId, string Title, string DevicePath, Guid TimeFileId,
    Guid SourceId, string Fingerprint, ReaderProgressRow? Local, ReaderProgressRow? Import,
    long? ExportPosition, long AdditionalMilliseconds, bool PositionSkipped)
{
    public bool IsConflict { get; internal init; }
    public bool ImportOnly { get; internal init; }
    public bool LocalOnly { get; internal init; }
    public bool IsPdf => DevicePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
    public ReaderProgressRow? KindleProgress { get; internal init; }
    public bool CanUseComputer => ComputerPosition.HasValue;
    public double? BaselinePercent => Baseline?.ProgressPercent;
    public bool NeedsBaseline { get; internal init; }
    public bool HasChanges => IsConflict || NeedsBaseline || Import is not null || ExportPosition.HasValue || AdditionalMilliseconds > 0;
    internal long? ComputerPosition { get; init; }
    internal string? PdfTargetLocator { get; init; }
    internal KindleReadingBaseline? Baseline { get; init; }
    internal KindleReadingBaseline? DeviceBaseline { get; init; }
    internal string Edition { get; init; } = string.Empty;
    internal KindleProgressChoice? Choice { get; init; }

    internal KindleReadingChange Resolve(KindleProgressChoice choice)
    {
        if (!IsConflict) return this;
        var resolved = this with { IsConflict = false, Choice = choice };
        return choice switch
        {
            KindleProgressChoice.UseKindle when KindleProgress is not null => resolved with { Import = KindleProgress },
            KindleProgressChoice.UseComputer when CanUseComputer => resolved with { ExportPosition = ComputerPosition },
            _ => resolved with { PositionSkipped = true, Choice = KindleProgressChoice.Skip }
        };
    }
}

public sealed record KindleReadingPlan(IReadOnlyList<KindleReadingChange> Books)
{
    public bool HasChanges => Books.Any(b => b.HasChanges);
    public int Imported => Books.Count(b => b.Import is not null);
    public int Exported => Books.Count(b => b.ExportPosition.HasValue);
    public long Milliseconds => Books.Sum(b => b.AdditionalMilliseconds);
    public int Skipped => Books.Count(b => b.PositionSkipped);
    public int Conflicts => Books.Count(b => b.IsConflict);
    public int Baselines => Books.Count(b => b.NeedsBaseline);
    public bool IndexWriteFailed { get; internal init; }

    public KindleReadingPlan Resolve(IReadOnlyDictionary<Guid, KindleProgressChoice> choices) =>
        new(Books.Select(change => change.Resolve(choices.GetValueOrDefault(change.BookId))).ToArray());
}
