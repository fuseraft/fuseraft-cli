using System.Text.Json;

namespace fuseraft.Core.Bots;

/// <summary>Where a work item stands. Everything but done, failed and cancelled is open.</summary>
public static class WorkStates
{
    public const string Queued          = "queued";
    public const string Claimed         = "claimed";
    public const string Building        = "building";
    public const string InReview        = "inReview";
    public const string WaitingOnPerson = "waitingOnPerson";
    public const string Done            = "done";
    public const string Failed          = "failed";
    public const string Cancelled       = "cancelled";

    public static readonly IReadOnlyList<string> All = [Queued, Claimed, Building, InReview, WaitingOnPerson, Done, Failed, Cancelled];

    /// <summary>The states an owner moves its item to with <c>work_update</c>.</summary>
    public static readonly IReadOnlyList<string> OwnerSet = [Building, InReview, Done, Failed];

    public static bool IsOpen(string state) => state is not (Done or Failed or Cancelled);

    /// <summary>States in which an item belongs to a bot that is working on it.</summary>
    public static bool IsActive(string state) => state is Claimed or Building or InReview;
}

/// <summary>One step in a work item's life: who moved it where, and why.</summary>
public sealed class WorkEvent
{
    public DateTimeOffset At { get; set; }
    public string By { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string Station { get; set; } = string.Empty;
    public string? Note { get; set; }
    /// <summary>The bot wake that made the change, so its cost goes to the items it worked on.</summary>
    public string? Run { get; set; }
}

/// <summary>Why an item waits on a person, and for whom.</summary>
public sealed class WorkWait
{
    public string Reason { get; set; } = string.Empty;
    /// <summary>A user name or crew role that should answer; null for anyone.</summary>
    public string? Person { get; set; }
    public DateTimeOffset Since { get; set; }
}

/// <summary>
/// A piece of work the crew carries across wakes, runs and machines: which station has it, where it stands, what it
/// waits on, what it cost, and its history.
/// </summary>
public sealed class WorkItem
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Detail { get; set; }
    /// <summary>Where it came from: <c>person:sam</c>, <c>bot:triage</c>, <c>poll:triage/412</c>.</summary>
    public string? Source { get; set; }
    /// <summary>The bot whose station it's at.</summary>
    public string Station { get; set; } = string.Empty;
    public string State { get; set; } = WorkStates.Queued;
    /// <summary>The bot working on it; null while it's queued or waiting on a person.</summary>
    public string? Owner { get; set; }
    /// <summary>Items that must be done before this one can be taken.</summary>
    public List<string> DependsOn { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public WorkWait? WaitingOn { get; set; }
    /// <summary>Tokens of the wakes that worked on it, shared between the items each wake touched.</summary>
    public long Tokens { get; set; }
    public int Wakes { get; set; }
    /// <summary>Times it was sent back to a station it had already been at: rework.</summary>
    public int Returns { get; set; }
    /// <summary>The branch it's built on, when a bot says so.</summary>
    public string? Branch { get; set; }
    /// <summary>The gate reports its team runs wrote, as paths in the project.</summary>
    public List<string> Reports { get; set; } = [];
    /// <summary>Times the owner was nudged for making no progress since its last change.</summary>
    public int Nudges { get; set; }
    public DateTimeOffset? NudgedAt { get; set; }
    public List<WorkEvent> History { get; set; } = [];

    public bool IsOpen => WorkStates.IsOpen(State);
}

/// <summary>
/// A project's work items, in the fuseraft home beside the crew's state (<c>~/.fuseraft/bots/&lt;project&gt;/items.json</c>)
/// and carried in the crew's lease to whichever machine runs the crew. Every change goes through <see cref="Change"/> or
/// <see cref="Add"/>, which record it in the item's history.
/// </summary>
public sealed class WorkItemStore
{
    /// <summary>How long a finished item is kept (and carried in the lease) before it's dropped.</summary>
    public static readonly TimeSpan KeepFinished = TimeSpan.FromDays(30);

    private readonly Func<DateTimeOffset> _now;

    public WorkItemStore(string projectRoot, Func<DateTimeOffset>? clock = null)
    {
        ProjectRoot = Path.GetFullPath(projectRoot);
        Root        = Path.Combine(FuseraftPaths.GlobalRoot, "bots", FuseraftPaths.ProjectSlug(ProjectRoot));
        _now        = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public string ProjectRoot { get; }
    public string Root { get; }

    /// <summary>The bot wake making changes through this store, recorded on each one.</summary>
    public string? RunId { get; init; }
    public string ItemsPath => Path.Combine(Root, "items.json");
    private string MutexPath => Path.Combine(Root, "items.lock");

    public List<WorkItem> Load() => BotStore.Read<List<WorkItem>>(ItemsPath) ?? [];

    public WorkItem? Get(string id) => Load().FirstOrDefault(i => i.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Items at <paramref name="station"/> that it can take now: queued, with every dependency done.</summary>
    public static IEnumerable<WorkItem> Ready(IReadOnlyList<WorkItem> items, string station) =>
        items.Where(i => i.State == WorkStates.Queued && i.Station == station && DependenciesDone(items, i));

    public static bool DependenciesDone(IReadOnlyList<WorkItem> items, WorkItem item) =>
        item.DependsOn.All(d => items.FirstOrDefault(x => x.Id == d) is { State: WorkStates.Done });

    public WorkItem Add(string title, string station, string by, string? detail = null, string? source = null, IEnumerable<string>? dependsOn = null)
    {
        if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("A work item needs a title.");
        if (string.IsNullOrWhiteSpace(station)) throw new ArgumentException("A work item needs a station: the bot that takes it.");
        return Update(items =>
        {
            var deps = (dependsOn ?? []).Select(d => d.Trim()).Where(d => d.Length > 0).Distinct().ToList();
            foreach (var d in deps)
                if (items.All(i => i.Id != d)) throw new ArgumentException($"No work item '{d}' to depend on.");
            if (source is not null && items.FirstOrDefault(i => i.Source == source) is { } same) return same;
            var now  = _now();
            var item = new WorkItem
            {
                Id        = "w" + BotStore.NewId(items.Select(i => i.Id.TrimStart('w'))),
                Title     = Flatten(title, 200),
                Detail    = string.IsNullOrWhiteSpace(detail) ? null : detail.Trim(),
                Source    = source,
                Station   = station.Trim(),
                DependsOn = deps,
                CreatedAt = now,
                UpdatedAt = now,
            };
            item.History.Add(new WorkEvent { At = now, By = by, State = item.State, Station = item.Station, Note = "added", Run = RunId });
            items.Add(item);
            return item;
        });
    }

    /// <summary>
    /// Changes one item and records it: <paramref name="change"/> returns null to go ahead, or why it can't. Throws
    /// <see cref="ArgumentException"/> with that reason, or when there's no such item.
    /// </summary>
    public WorkItem Change(string id, string by, Func<WorkItem, IReadOnlyList<WorkItem>, string?> change, string? note = null)
    {
        return Update(items =>
        {
            var item = items.FirstOrDefault(i => i.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"No work item '{id}'.");
            var stationBefore = item.Station;
            if (change(item, items) is { } refused) throw new ArgumentException(refused);
            if (item.Station != stationBefore && item.History.Any(h => h.Station == item.Station)) item.Returns++;
            if (item.State != WorkStates.WaitingOnPerson) item.WaitingOn = null;
            item.UpdatedAt = _now();
            item.Nudges    = 0;
            item.NudgedAt  = null;
            item.History.Add(new WorkEvent { At = item.UpdatedAt, By = by, State = item.State, Station = item.Station,
                                             Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(), Run = RunId });
            return item;
        });
    }

    /// <summary>Records something about an item without moving it (a nudge, a cost), keeping its last-change time.</summary>
    public void Touch(Action<List<WorkItem>> touch) => Update(items => { touch(items); return 0; });

    /// <summary>Merges items from another machine (the lease): an item is taken from whichever side changed it last.</summary>
    public void Merge(IEnumerable<WorkItem> incoming) => Update(items =>
    {
        foreach (var other in incoming)
        {
            var at = items.FindIndex(i => i.Id == other.Id);
            if (at < 0) items.Add(other);
            else if (other.UpdatedAt > items[at].UpdatedAt) items[at] = other;
        }
        return 0;
    });

    /// <summary>What to carry in the lease: every open item, and finished ones younger than <see cref="KeepFinished"/>.</summary>
    public List<WorkItem> ForLease() => [.. Load().Where(i => i.IsOpen || _now() - i.UpdatedAt < KeepFinished)];

    private T Update<T>(Func<List<WorkItem>, T> update)
    {
        Directory.CreateDirectory(Root);
        using var _ = Lock();
        var items  = Load();
        var result = update(items);
        var cutoff = _now() - KeepFinished;
        items.RemoveAll(i => !i.IsOpen && i.UpdatedAt < cutoff);
        BotStore.WriteAtomic(ItemsPath, JsonSerializer.Serialize(items, BotStore.Json));
        return result;
    }

    private IDisposable Lock()
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try { return new FileStream(MutexPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (DateTime.UtcNow < deadline) { Thread.Sleep(25); }
        }
    }

    /// <summary>Text on one line and short, as titles and reasons are shown.</summary>
    public static string Flatten(string text, int max)
    {
        var flat = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new string([.. w.Where(c => !char.IsControl(c))])));
        return flat.Length > max ? flat[..max] + "…" : flat;
    }
}

/// <summary>The moves a work item can make, checked: shared by the bots' tools, <c>fuseraft work</c> and the tick.</summary>
public static class WorkFlow
{
    public static WorkItem Take(WorkItemStore store, string id, string bot) => store.Change(id, $"bot:{bot}", (item, items) =>
    {
        if (item.State != WorkStates.Queued) return $"{item.Id} is {item.State}, not queued.";
        if (item.Station != bot) return $"{item.Id} is queued for {item.Station}, not you.";
        if (!WorkItemStore.DependenciesDone(items, item))
            return $"{item.Id} waits on {string.Join(", ", item.DependsOn.Where(d => items.FirstOrDefault(x => x.Id == d)?.State != WorkStates.Done))}.";
        item.State = WorkStates.Claimed;
        item.Owner = bot;
        return null;
    }, "taken");

    public static WorkItem Set(WorkItemStore store, string id, string bot, string state, string? note, string? branch = null) =>
        store.Change(id, $"bot:{bot}", (item, _) =>
        {
            if (!WorkStates.OwnerSet.Contains(state)) return $"'{state}' isn't a state you set: {string.Join(", ", WorkStates.OwnerSet)}.";
            if (item.Owner != bot) return $"{item.Id} isn't yours (owner: {item.Owner ?? "none"}). Take it with work_take first.";
            item.State = state;
            if (!string.IsNullOrWhiteSpace(branch)) item.Branch = branch.Trim();
            if (!WorkStates.IsOpen(state)) item.Owner = null;
            return null;
        }, note);

    public static WorkItem Pass(WorkItemStore store, string id, string by, string station, string? note, bool mustOwn) =>
        store.Change(id, by, (item, _) =>
        {
            if (!item.IsOpen) return $"{item.Id} is {item.State}.";
            if (mustOwn && item.Owner != by.Replace("bot:", "")) return $"{item.Id} isn't yours (owner: {item.Owner ?? "none"}).";
            item.Station = station.Trim();
            item.State   = WorkStates.Queued;
            item.Owner   = null;
            return null;
        }, note);

    public static WorkItem Block(WorkItemStore store, string id, string by, string reason, string? person) =>
        store.Change(id, by, (item, _) =>
        {
            if (!item.IsOpen) return $"{item.Id} is {item.State}.";
            if (string.IsNullOrWhiteSpace(reason)) return "Say what the item waits on.";
            item.State     = WorkStates.WaitingOnPerson;
            item.Owner     = null;
            item.WaitingOn = new WorkWait { Reason = WorkItemStore.Flatten(reason, 500), Person = string.IsNullOrWhiteSpace(person) ? null : person.Trim(), Since = DateTimeOffset.UtcNow };
            return null;
        }, reason);

    /// <summary>A person's answer to an item waiting on them: back in the queue, at <paramref name="station"/> or where it was.</summary>
    public static WorkItem Resolve(WorkItemStore store, string id, string person, string answer, string? station) =>
        store.Change(id, $"person:{person}", (item, _) =>
        {
            if (item.State != WorkStates.WaitingOnPerson) return $"{item.Id} isn't waiting on a person (it's {item.State}).";
            if (string.IsNullOrWhiteSpace(answer)) return "The answer is empty.";
            if (!string.IsNullOrWhiteSpace(station)) item.Station = station.Trim();
            item.State = WorkStates.Queued;
            return null;
        }, answer);

    public static WorkItem Cancel(WorkItemStore store, string id, string person, string? why) =>
        store.Change(id, $"person:{person}", (item, _) =>
        {
            if (!item.IsOpen) return $"{item.Id} is already {item.State}.";
            item.State = WorkStates.Cancelled;
            item.Owner = null;
            return null;
        }, why ?? "cancelled");

    public static WorkItem Retry(WorkItemStore store, string id, string person, string? station) =>
        store.Change(id, $"person:{person}", (item, _) =>
        {
            if (item.State is not (WorkStates.Failed or WorkStates.Cancelled)) return $"{item.Id} is {item.State}; only a failed or cancelled item is retried.";
            if (!string.IsNullOrWhiteSpace(station)) item.Station = station.Trim();
            item.State = WorkStates.Queued;
            return null;
        }, "retried");

    /// <summary>One line for a bot or a person: id, state, station, title.</summary>
    public static string Line(WorkItem i) =>
        $"{i.Id} [{i.State}{(i.Owner is { } o && WorkStates.IsActive(i.State) ? $" by {o}" : "")}] at {i.Station}: \"{i.Title}\"" +
        (i.DependsOn.Count > 0 ? $" (after {string.Join(", ", i.DependsOn)})" : "") +
        (i.WaitingOn is { } w ? $" waiting: {w.Reason}{(w.Person is { } p ? $" (for {p})" : "")}" : "");
}
