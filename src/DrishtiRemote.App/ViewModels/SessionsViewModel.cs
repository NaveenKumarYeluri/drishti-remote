using System.Collections.ObjectModel;
using DrishtiRemote.Core.Session;
using DrishtiRemote.Core.Storage;

namespace DrishtiRemote.App.ViewModels;

public sealed class SessionHistoryRow
{
    public required string PeerName { get; init; }
    public required string DirectionLabel { get; init; }
    public required string ModeLabel { get; init; }
    public required string AuthLabel { get; init; }
    public required string OutcomeLabel { get; init; }
    public required string DurationText { get; init; }
    public required string WhenText { get; init; }
    public required string Glyph { get; init; }
    public bool IsSuccess { get; init; }
    public bool IsFailure { get; init; }
    public string DetailLine => $"{DirectionLabel} · {ModeLabel} · {AuthLabel}";
}

public sealed class SessionsViewModel : ObservableObject
{
    private readonly Action _clearHistory;
    private bool _isEmpty = true;

    public SessionsViewModel(Action clearHistory)
    {
        _clearHistory = clearHistory;
        ClearCommand = new RelayCommand(() => _clearHistory(), () => !IsEmpty);
    }

    public ObservableCollection<SessionHistoryRow> Items { get; } = [];

    public bool IsEmpty
    {
        get => _isEmpty;
        private set
        {
            if (SetProperty(ref _isEmpty, value))
            {
                ClearCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public RelayCommand ClearCommand { get; }

    public void Refresh(IEnumerable<SessionHistoryEntry> entries)
    {
        Items.Clear();
        foreach (var entry in entries)
        {
            Items.Add(CreateRow(entry));
        }

        IsEmpty = Items.Count == 0;
        OnPropertyChanged(nameof(HasItems));
    }

    public bool HasItems => !IsEmpty;

    private static SessionHistoryRow CreateRow(SessionHistoryEntry entry)
    {
        var incoming = string.Equals(entry.Direction, "incoming", StringComparison.OrdinalIgnoreCase);
        var modeLabel = entry.Mode switch
        {
            var m when string.Equals(m, "direct", StringComparison.OrdinalIgnoreCase) => "Direct",
            var m when string.Equals(m, "p2p", StringComparison.OrdinalIgnoreCase) => "Direct P2P",
            _ => "Relay",
        };
        var authLabel = string.Equals(entry.AuthMode, "password", StringComparison.OrdinalIgnoreCase) ? "Password" : "One-time code";

        var (outcomeLabel, success, failure) = entry.Outcome switch
        {
            "completed" => ("Completed", true, false),
            "closed" => ("Closed", true, false),
            "disconnected" => ("Disconnected", true, false),
            "error" => ("Failed", false, true),
            HandshakeErrors.Rejected => ("Declined", false, true),
            HandshakeErrors.ApprovalTimeout => ("Timed out", false, true),
            HandshakeErrors.AuthFailed => ("Wrong credentials", false, true),
            HandshakeErrors.ConnectionClosed => ("Disconnected", true, false),
            HandshakeErrors.UnattendedDisabled => ("Unattended off", false, true),
            HandshakeErrors.ConnectionsDisabled => ("Host not accepting", false, true),
            "connection_lost" => ("Connection lost", false, true),
            "security_error" => ("Security error", false, true),
            _ => (entry.Outcome, false, false),
        };

        return new SessionHistoryRow
        {
            PeerName = string.IsNullOrWhiteSpace(entry.PeerName) ? "Unknown device" : entry.PeerName,
            DirectionLabel = incoming ? "Incoming" : "Outgoing",
            ModeLabel = modeLabel,
            AuthLabel = authLabel,
            OutcomeLabel = outcomeLabel,
            DurationText = FormatDuration(entry.DurationSeconds),
            WhenText = DateTime.SpecifyKind(entry.TimestampUtc, DateTimeKind.Utc).ToLocalTime().ToString("MMM d, HH:mm"),
            Glyph = incoming ? "\uE896" : "\uE898",
            IsSuccess = success,
            IsFailure = failure,
        };
    }

    private static string FormatDuration(int seconds)
    {
        if (seconds <= 0)
        {
            return string.Empty;
        }

        if (seconds < 60)
        {
            return $"{seconds}s";
        }

        var minutes = seconds / 60;
        var remainder = seconds % 60;
        if (minutes < 60)
        {
            return remainder == 0 ? $"{minutes}m" : $"{minutes}m {remainder}s";
        }

        var hours = minutes / 60;
        minutes %= 60;
        return minutes == 0 ? $"{hours}h" : $"{hours}h {minutes}m";
    }
}
