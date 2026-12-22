namespace DiscordBot.Worker;

// One incident per continuous outage. A failed confirmation resets the recovery streak.
internal sealed class Health(Diagnostics _log, Operation _operation)
{
    private Incident? M_Incident;
    private int M_Passes;
    private int M_Failures;
    internal bool Pending => M_Incident != null;
    internal string Status { get; private set; } = "미확인";

    internal void Restore(IEnumerable<Incident> _history)
    {
        M_Incident = _history.FirstOrDefault(_item => _item.Event == _operation &&
            _item.Limit == 0 && _item.State is Recovery.First or Recovery.Scheduled);
        if (M_Incident != null)
        {
            M_Failures = M_Incident.Attempt;
            M_Passes = 0;
            Status = "장애";
        }
    }

    internal async Task CheckAsync(Func<CancellationToken, Task> _probe, CancellationToken _token)
    {
        try
        {
            await _probe(_token);
            _token.ThrowIfCancellationRequested();
        }
        catch (Exception error) when (!_token.IsCancellationRequested)
        {
            M_Passes = 0;
            Status = "장애";
            M_Failures++;
            if (M_Incident == null || M_Failures % 10 == 0 || M_Incident.Causes.FirstOrDefault()?.Type != error.GetType().Name)
            {
                M_Incident = _log.Report(error, _operation, M_Incident?.CorrelationId ?? Guid.NewGuid(),
                    M_Incident == null ? Recovery.First : Recovery.Scheduled, M_Failures, 0);
            }
            return;
        }
        if (M_Incident != null)
        {
            if (++M_Passes < 2)
            {
                Status = "회복 확인 중 · 1/2";
                return;
            }
            _log.Transition(M_Incident, Recovery.Recovered, M_Failures + 2);
            M_Failures = 0;
            M_Incident = null;
        }
        Status = "정상";
    }
}
