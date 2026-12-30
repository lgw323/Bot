using System.Security.Cryptography;
using System.Text.Json;

namespace DiscordBot.Worker;

internal sealed class CodexCleanup
{
    public DateTimeOffset? Attempt { get; set; }
    public DateTimeOffset? Success { get; set; }
    public DateTimeOffset? Failure { get; set; }
    public DateTimeOffset? Full { get; set; }
    public string? Checked { get; set; }
    public CodexTarget? Deleting { get; set; }
    public int Reconciled { get; set; }
    public int Removed { get; set; }
    public int Protected { get; set; }
    public int Unknown { get; set; }
    public int Failed { get; set; }
    public int Targets { get; set; }
}

internal static class CodexRetention
{
    private sealed record Candidate(CodexCase Case, CodexTarget Target, CodexRow? Replacement);

    internal static string Revision(CodexState _state, DateTimeOffset _now) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            _state.Panel,
            _state.Repost,
            Cases = _state.Cases.Where(_c => _c.Outstanding().Any()).Select(_c => new
            {
                _c.Current.Kind,
                _c.Current.EventTime,
                _c.CompletedAt,
                _c.Message,
                _c.MissingSince,
                _c.NextHours,
                _c.Pending,
                Expired = Ended(_c, _now),
                Proof = _c.Outstanding()
            })
        })));

    private static bool Ended(CodexCase _case, DateTimeOffset _now) =>
        CodexMaintenance.Expired(_case, _now) || !_case.Current.Reset && _case.Current.Ends <= _now;

    internal static bool Ready(CodexState _state, DateTimeOffset _now) =>
        !_state.IncompleteFeed && !_state.Activity.DeliveryBlocked && CodexPanel.Status(_state, _now) == "정상 감시 중" &&
        _state.Repost is not ({ Message: null } or { Remaining.Length: > 0 }) && _state.Panel?.Message != null;

    // A full scan is for initial reconciliation and daily drift. In between only known IDs are needed.
    private static async Task<List<CodexRow>> ReadAsync(ICodexArchive _archive, HashSet<ulong> _known,
        bool _full, CancellationToken _token)
    {
        List<CodexRow> rows = [];
        if (!_full)
        {
            foreach (ulong id in _known)
            {
                if (await _archive.LookupAsync(id, _token) is { } row) { rows.Add(row); }
            }
            return rows;
        }
        ulong? before = null;
        while (true)
        {
            var page = await _archive.ReadPageAsync(before, _token);
            if (page.Length == 0) { return rows; }
            if (page.Length > 100 || page.Any(_r => _r.Id == 0 || _r.Id >= before)) { throw new InvalidDataException(); }
            rows.AddRange(page);
            before = page.Min(_r => _r.Id);
            if (page.Length < 100) { return rows; }
        }
    }

    internal static async Task<CodexReview> SweepAsync(CodexState _state, CodexSnapshot _source,
        DateTimeOffset _now, ICodexArchive _archive, Action _save, CancellationToken _token)
    {
        var audit = _state.Cleanup;
        CodexReview Report(int _removed = 0) =>
            new(null, audit.Targets, audit.Protected, audit.Unknown, _removed, audit.Failed, _state.Repost?.Message != null);
        if (_source.Incomplete || !Ready(_state, _now)) { return Report(); }
        await _archive.ValidateAsync(_token);
        var panel = _state.Panel!;
        var proof = _state.Cases.SelectMany(_c => _c.Outstanding().Select(_t => (Case: _c, Target: _t)))
            .ToLookup(_x => _x.Target.Id);
        // A crash between Discord's DELETE and the state write must not cause a replay or a false success.
        if (audit.Deleting is { } pending)
        {
            if (proof[pending.Id].ToArray() is not [var owner] || owner.Target != pending) { throw new InvalidDataException(); }
            if (await _archive.LookupAsync(pending.Id, _token) == null)
            {
                owner.Case.Retire(pending.Id);
                audit.Reconciled++;
            }
            audit.Deleting = null;
            _save();
        }
        var known = proof.Select(_g => _g.Key).ToHashSet();
        known.Add(panel.Message!.Value);
        bool full = audit.Full == null || audit.Full <= _now.AddDays(-1);
        var rows = await ReadAsync(_archive, known, full, _token);
        if (!rows.Any(_r => _r.Id == panel.Message && _r.Panel == panel.Nonce) ||
            rows.DistinctBy(_r => _r.Id).Count() != rows.Count) { throw new InvalidDataException(); }

        var matched = new Dictionary<ulong, CodexRow>();
        int unknown = 0;
        foreach (var row in rows)
        {
            if (row.Id == panel.Message || row.Panel != null) { continue; }
            if (proof[row.Id].ToArray() is not [var p] || row.Receipt != p.Target.Receipt ||
                row.Id == _state.Repost?.Message && row.Receipt != _state.Repost.Receipt)
            {
                if (proof.Contains(row.Id) || row.Receipt != null) { unknown++; }
                continue;
            }
            matched.Add(row.Id, row);
        }
        CodexRow? Current(CodexCase _c) =>
            _c.Message is { } id && _c.History.LastOrDefault()?.Message == id &&
            matched.TryGetValue(id, out var row) && row.Receipt == _c.History[^1].Receipt ? row : null;

        // A delayed edit or a manual repost cannot make an old event the newest completion.
        static DateTimeOffset Time(CodexCase _c) => _c.CompletedAt ?? _c.Current.EventTime;
        var results = _state.Cases.Where(_c => _c.Current.Completed && _c.Outstanding().Any())
            .OrderByDescending(Time).ToArray();
        var newest = results.FirstOrDefault();
        var anchor = newest != null && newest.Pending == null && newest.MissingSince == null &&
            newest.NextHours == 0 && (results.Length == 1 || Time(results[1]) < Time(newest)) &&
            Current(newest) is { Completed: true } verified ? verified : null;
        List<Candidate> targets = [];
        foreach (var row in matched.Values)
        {
            var (entry, target) = proof[row.Id].Single();
            if (row.Pinned || entry.Pending != null || entry.NextHours != 0 ||
                entry.MissingSince != null && entry.Current.Kind == CodexKind.Watch && !Ended(entry, _now) ||
                _state.Repost is { } rp && row.Id == rp.Message && !entry.Keys.Contains(rp.Key)) { continue; }
            var current = Current(entry);
            if (Ended(entry, _now)) { targets.Add(new(entry, target, null)); }
            else if (anchor != null && entry.Current.Result && entry != newest && Time(entry) < Time(newest!))
            {
                targets.Add(new(entry, target, anchor));
            }
            else if (current != null && current.Id != row.Id && (!entry.Current.Completed || current.Completed))
            {
                targets.Add(new(entry, target, current));
            }
        }

        audit.Unknown = unknown;
        audit.Protected = rows.Count - targets.Count - unknown;
        audit.Targets = targets.Count;
        audit.Failed = 0;
        audit.Attempt = _now;
        audit.Checked = null;
        if (full) { audit.Full = _now; }
        _save(); // Record the read-only plan before any destructive request.
        int removed = 0;
        foreach (var candidate in targets.Take(5))
        {
            _token.ThrowIfCancellationRequested();
            if (candidate.Replacement is { } keep && await _archive.LookupAsync(keep.Id, _token) != keep)
            {
                audit.Failed++;
                continue;
            }
            audit.Deleting = candidate.Target;
            _save();
            if (await _archive.RemoveAsync(candidate.Target, _token))
            {
                candidate.Case.Retire(candidate.Target.Id);
                audit.Removed++;
                removed++;
            }
            else if (await _archive.LookupAsync(candidate.Target.Id, _token) == null)
            {
                candidate.Case.Retire(candidate.Target.Id);
                audit.Reconciled++;
            }
            else { audit.Failed++; }
            audit.Deleting = null;
            _save();
        }
        if (audit.Failed > 0) { audit.Failure = _now; }
        else { audit.Success = _now; }
        audit.Checked = targets.Count == removed ? Revision(_state, _now) : null;
        _save();
        return Report(removed);
    }
}
