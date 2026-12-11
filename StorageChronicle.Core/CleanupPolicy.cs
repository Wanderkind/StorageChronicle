using System.Globalization;

namespace StorageChronicle.Core;

public sealed record CleanupStopDecision(bool Stop, CleanupStatus Status);

public sealed record CleanupRunCheck(bool Allowed, string Message);

/// <summary>
/// Projected outcome of an interactive cleanup from summed reviewed file sizes. Measured
/// free-space change can differ: other programs write and free space, and file length is not
/// guaranteed reclaimable space.
/// </summary>
public sealed record CleanupProjection(
    int EntriesNeeded,
    long BytesNeeded,
    long ProjectedFreeBytes,
    long PossibleOvershootBytes,
    long ShortfallBytes,
    long SelectedBytes);

/// <summary>
/// Stop rules for interactive cleanup. Scheduled cleanup keeps its own threshold policy and
/// never uses these modes. The engine applies the same rules before each deletion.
/// </summary>
public static class CleanupPolicy
{
    public const long GiB = 1_073_741_824L;

    public static CleanupStopDecision Evaluate(CleanupMode mode, long startFreeBytes, long currentFreeBytes,
        long targetBytes, long? requestedBytes) => mode switch
    {
        CleanupMode.ReachTarget => new(currentFreeBytes >= targetBytes, CleanupStatus.TargetReached),
        CleanupMode.FreeAmount => new(requestedBytes is { } goal && currentFreeBytes > startFreeBytes &&
            currentFreeBytes - startFreeBytes >= goal, CleanupStatus.TargetReached),
        CleanupMode.AllSelected => new(false, CleanupStatus.SelectionCompleted),
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    public static CleanupRunCheck CanRun(CleanupMode mode, long currentFreeBytes, long targetBytes, int selectedCount, long? requestedBytes)
    {
        if (selectedCount <= 0)
            return new(false, "Select at least one reviewed file.");
        return mode switch
        {
            CleanupMode.ReachTarget when currentFreeBytes >= targetBytes =>
                new(false, "The drive already meets its target. Choose another mode to remove selected files."),
            CleanupMode.FreeAmount when requestedBytes is not > 0 => new(false, "Enter a positive amount to free."),
            _ => new(true, "")
        };
    }

    public static CleanupProjection Project(CleanupMode mode, long currentFreeBytes, long targetBytes, long? requestedBytes,
        IReadOnlyList<long> selectedLengthsInOrder)
    {
        long selected = 0;
        foreach (long length in selectedLengthsInOrder)
            selected = checked(selected + Math.Max(0, length));

        long needed = mode switch
        {
            CleanupMode.ReachTarget => Math.Max(0, targetBytes - currentFreeBytes),
            CleanupMode.FreeAmount => Math.Max(0, requestedBytes ?? 0),
            _ => selected
        };

        int count = 0;
        long sum = 0;
        if (mode == CleanupMode.AllSelected)
        {
            count = selectedLengthsInOrder.Count;
            sum = selected;
        }
        else
        {
            foreach (long length in selectedLengthsInOrder)
            {
                if (sum >= needed)
                    break;
                sum = checked(sum + Math.Max(0, length));
                count++;
            }
        }

        long overshoot = mode == CleanupMode.AllSelected ? 0 : Math.Max(0, sum - needed);
        long shortfall = Math.Max(0, needed - sum);
        return new(count, needed, checked(currentFreeBytes + sum), overshoot, shortfall, selected);
    }

    /// <summary>
    /// Parses a positive GiB amount using the user's culture. Rejects zero, negative values,
    /// non-finite values and amounts that would overflow when converted to bytes.
    /// </summary>
    public static bool TryParseGiB(string? text, CultureInfo culture, out long bytes, out string? error)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(text) ||
            !decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands | NumberStyles.AllowLeadingWhite |
                NumberStyles.AllowTrailingWhite | NumberStyles.AllowLeadingSign, culture, out decimal gib))
        {
            error = "Enter the amount to free in GiB, for example 1.5.";
            return false;
        }
        if (gib <= 0)
        {
            error = "Enter an amount greater than zero.";
            return false;
        }
        try
        {
            decimal value = decimal.Round(gib * GiB, 0, MidpointRounding.AwayFromZero);
            if (value > long.MaxValue / 2 || value < 1)
            {
                error = "The amount is too large.";
                return false;
            }
            bytes = checked((long)value);
            error = null;
            return true;
        }
        catch (OverflowException)
        {
            error = "The amount is too large.";
            return false;
        }
    }

    public static string FormatGiB(long? bytes, CultureInfo? culture = null) =>
        bytes is { } value ? (value / (double)GiB).ToString("N2", culture ?? CultureInfo.CurrentCulture) + " GiB" : "unavailable";
}
