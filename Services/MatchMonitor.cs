using System.Net;
using System.Net.Http;

namespace ValoTools.Services;

public sealed record MonitorUpdate(string Status, string Message, string? Region = null, bool IsError = false);

public sealed class MatchMonitor(RiotClient client, Agent agent, Action<MonitorUpdate> report)
{
    private readonly Dictionary<string, int> _attempts = [];
    private readonly HashSet<string> _appliedLoadoutKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _checkedLockedMatches = new(StringComparer.OrdinalIgnoreCase);
    private string? _currentMatch;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try { await TickAsync(cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception ex) { report(new MonitorUpdate(Loc.Get("Agents_StatusConnError"), ex.Message, IsError: true)); }
            await Task.Delay(850, cancellationToken);
        }
    }

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        var context = await client.GetContextAsync(cancellationToken);
        if (context is null)
        {
            _currentMatch = null;
            report(new MonitorUpdate(Loc.Get("Monitor_WaitingValorantStatus"), Loc.Get("Monitor_WaitingValorantMsg")));
            return;
        }

        var matchId = await client.GetPregameMatchIdAsync(context, cancellationToken);
        if (string.IsNullOrWhiteSpace(matchId))
        {
            _currentMatch = null;
            report(new MonitorUpdate(Loc.Get("Monitor_WaitingMatchStatus"), Loc.Get("Monitor_WaitingMatchMsg"), context.Route.Label));
            return;
        }

        if (_currentMatch != matchId)
        {
            _currentMatch = matchId;
            report(new MonitorUpdate(Loc.Get("Monitor_MatchFoundStatus"), Loc.Get("Monitor_MatchFoundMsg"), context.Route.Label));
        }
        if (_attempts.GetValueOrDefault(matchId) >= 3)
        {
            if (!_checkedLockedMatches.Contains(matchId) && SettingsStore.LoadAutoApplyAgentLoadouts() && AgentLoadoutStore.CountPresets() > 0)
            {
                var postState = await client.GetPregameStateAsync(context, matchId, cancellationToken);
                if (postState is { Phase: "character_select_active", PlayerSelectionState: "locked" } &&
                    !string.IsNullOrWhiteSpace(postState.CharacterId))
                {
                    _checkedLockedMatches.Add(matchId);
                    await TryApplyAgentLoadoutAsync(context, matchId, postState.CharacterId, cancellationToken);
                }
            }
            return;
        }

        var state = await client.GetPregameStateAsync(context, matchId, cancellationToken);
        if (state is null || state.Phase != "character_select_active") return;
        if (state.PlayerSelectionState == "locked")
        {
            _attempts[matchId] = 3;
            _checkedLockedMatches.Add(matchId);
            var baseMsg = Loc.Get("Monitor_AlreadyLockedMsg");
            var applied = await TryApplyAgentLoadoutAsync(context, matchId, state.CharacterId ?? agent.Id, cancellationToken);
            report(new MonitorUpdate(
                Loc.Get("Monitor_AlreadyLockedStatus"),
                applied ? Loc.Format("Monitor_SkinsAppliedSuffix", baseMsg) : baseMsg,
                context.Route.Label));
            return;
        }

        _attempts[matchId] = _attempts.GetValueOrDefault(matchId) + 1;
        try
        {
            var locked = await client.LockAgentAsync(context, matchId, agent.Id, cancellationToken);
            if (locked)
            {
                _attempts[matchId] = 3;
                _checkedLockedMatches.Add(matchId);
                var lockMsg = Loc.Format("Monitor_LockedSuccessMsg", agent.Name);
                var applied = await TryApplyAgentLoadoutAsync(context, matchId, agent.Id, cancellationToken);
                report(new MonitorUpdate(
                    Loc.Get("Monitor_LockedSuccessStatus"),
                    applied ? Loc.Format("Monitor_SkinsAppliedSuffix", lockMsg) : lockMsg,
                    context.Route.Label));
            }
            else
            {
                report(new MonitorUpdate(Loc.Get("Monitor_UncertainStatus"),
                    Loc.Get("Monitor_UncertainMsg"), context.Route.Label, true));
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.Conflict)
        {
            _attempts[matchId] = 3;
            report(new MonitorUpdate(Loc.Get("Monitor_LockFailedStatus"), ex.Message, context.Route.Label, true));
        }
    }

    private async Task<bool> TryApplyAgentLoadoutAsync(
        RiotContext context, string matchId, string lockedAgentId, CancellationToken cancellationToken)
    {
        if (!SettingsStore.LoadAutoApplyAgentLoadouts() || string.IsNullOrWhiteSpace(lockedAgentId))
            return false;
        var key = $"{matchId}:{lockedAgentId}";
        if (_appliedLoadoutKeys.Contains(key))
            return false;

        var preset = AgentLoadoutStore.GetPreset(lockedAgentId);
        if (preset is null)
        {
            _appliedLoadoutKeys.Add(key);
            return false;
        }

        try
        {
            await client.SetPlayerPersonalizationAsync(
                context, preset.Guns, preset.ActiveExpressionsRawJson, preset.SpraysRawJson, preset.IdentityRawJson, cancellationToken);
            _appliedLoadoutKeys.Add(key);
            return true;
        }
        catch (Exception ex)
        {
            DebugConsole.WriteLine($"[AGENT LOADOUT] Pregame auto-apply failed: {ex.GetType().Name}.");
            return false;
        }
    }
}
