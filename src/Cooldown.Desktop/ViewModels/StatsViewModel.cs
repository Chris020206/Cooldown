using Cooldown.Desktop.IPC;

namespace Cooldown.Desktop.ViewModels;

public sealed record StatsRow(string Label, string Today, string Week, string Total);

public sealed class StatsViewModel : ObservableObject
{
    private IReadOnlyList<StatsRow> _rows = [];

    public StatsViewModel() => Show(new StatsResponse());

    public IReadOnlyList<StatsRow> Rows
    {
        get => _rows;
        private set => SetProperty(ref _rows, value);
    }

    public void Show(StatsResponse stats)
    {
        StatsRow Row(string label, Func<StatsDto, string> format) =>
            new(label, format(stats.Today), format(stats.Week), format(stats.Total));

        Rows =
        [
            Row("Locks", s => s.Locks.ToString()),
            Row("Time locked", s => FormatTime(s.LockedSeconds)),
            Row("Apps closed", s => s.AppsClosed.ToString())
        ];
    }

    private static string FormatTime(long seconds)
    {
        var minutes = seconds / 60;
        return minutes < 60 ? $"{minutes} min" : minutes < 100 * 60 && minutes % 60 != 0 ? $"{minutes / 60} h {minutes % 60} min" : $"{minutes / 60} h";
    }
}
