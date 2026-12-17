using System.Text.Json;
using Microsoft.Extensions.Logging;
using MimeKit;
using Neruna.Core.Accounts;

namespace Neruna.Core.Mail;

/// <summary>What <see cref="MailController"/> tells the rules Neruna applies itself to the mail in an inbox.</summary>
public interface IInboxRules
{
    /// <summary>The connection has rules that are switched on.</summary>
    Task<bool> HasRulesAsync(Guid connectionId, CancellationToken cancellationToken = default);

    /// <summary>A sync found new messages; called before they are stored, so none is missed should Neruna end now.</summary>
    Task ArrivedAsync(Guid connectionId, IReadOnlyCollection<MessageSummary> messages, CancellationToken cancellationToken = default);

    /// <summary>The inbox was synced: applies the rules to what arrived. Never throws for a server's refusal.</summary>
    Task RunAsync(ServiceConnection connection, MailFolder inbox, CancellationToken cancellationToken = default);

    /// <summary>The user puts these messages into the inbox: no rule takes them out again.</summary>
    Task PutBackAsync(Guid connectionId, IReadOnlyCollection<MessageSummary> messages, CancellationToken cancellationToken = default);

    /// <summary>A folder got a new id (renamed): rules moving into it follow.</summary>
    Task FolderRenamedAsync(Guid connectionId, string oldRemoteId, string newRemoteId, CancellationToken cancellationToken = default);
}

/// <summary>
/// "Regeln in Neruna": rules per account that Neruna applies itself while it is open – also where the mail server
/// offers none. They belong to this device only (no second device does the same again, e.g. forwards twice). New mail is
/// handled as soon as a sync finds it, before it is announced; what arrived while Neruna was closed is caught up with
/// the first sync. Same model as the server's rules (<see cref="ServerRule"/>).
/// </summary>
public sealed class LocalRuleService : IInboxRules, IDisposable
{
    /// <summary>Settings of this device only, never in a backup (<see cref="Cloud.SettingsBackupService"/>).</summary>
    public const string SettingPrefix = "rules.local.";

    private const string StatePrefix = SettingPrefix + "state.";
    private const int MaxAttempts = 5;
    private const int MaxRemembered = 1000;
    private const int MaxForwardsPerHour = 60;

    // The same message delivered twice at once (directly and through a list) is handled twice; one that comes back
    // later was put back by the user on another device.
    private static readonly TimeSpan PutBackAfter = TimeSpan.FromMinutes(10);

    // Some servers report an old message again (its flags changed): only what is dated after the last run counts as
    // new, with some days for mail that was long on its way or has a wrong date.
    private static readonly TimeSpan Tolerance = TimeSpan.FromDays(7);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly MailController _mail;
    private readonly IMailStore _store;
    private readonly IAccountStore _accounts;
    private readonly ISettingsStore _settings;
    private readonly MailTagService _tags;
    private readonly TimeProvider _time;
    private readonly ILogger<LocalRuleService> _logger;

    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly Queue<DateTimeOffset> _forwards = new();

    public LocalRuleService(MailController mail, IMailStore store, IAccountStore accounts, ISettingsStore settings, MailTagService tags, TimeProvider time, ILogger<LocalRuleService> logger)
    {
        ArgumentNullException.ThrowIfNull(mail);
        _mail = mail;
        _store = store;
        _accounts = accounts;
        _settings = settings;
        _tags = tags;
        _time = time;
        _logger = logger;
        mail.InboxRules = this;
    }

    public void Dispose()
    {
        _stateGate.Dispose();
        _runGate.Dispose();
    }

    /// <summary>All of them; body conditions download the message.</summary>
    public const ServerRuleFeatures Features = ServerRuleFeatures.Body | ServerRuleFeatures.Flag | ServerRuleFeatures.Forward
                                               | ServerRuleFeatures.Delete | ServerRuleFeatures.Stop;

    /// <summary>Rules moved mail into these folders (their counts changed). Raised on a background thread.</summary>
    public event EventHandler<IReadOnlyList<MailFolder>>? FoldersChanged;

    public async Task<IReadOnlyList<ServerRule>> GetRulesAsync(Guid connectionId, CancellationToken cancellationToken = default) =>
        Read<List<ServerRule>>(await _settings.GetAsync(RulesKey(connectionId), cancellationToken)) ?? [];

    public async Task SaveRulesAsync(Guid connectionId, IReadOnlyList<ServerRule> rules, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var before = await HasRulesAsync(connectionId, cancellationToken);
        var saved = rules.Select(r => r.Id is null ? r with { Id = Guid.NewGuid().ToString("N") } : r).ToList();
        if (!before)
        {
            // The first rules: from now on (the mail already there is left alone, see ApplyNowAsync).
            await ChangeStateAsync(connectionId, state => state with { Since = _time.GetUtcNow(), Pending = [] }, cancellationToken);
        }

        await _settings.SetAsync(RulesKey(connectionId), saved.Count == 0 ? null : JsonSerializer.Serialize(saved, Json), cancellationToken);
    }

    public async Task<bool> HasRulesAsync(Guid connectionId, CancellationToken cancellationToken = default) =>
        (await GetRulesAsync(connectionId, cancellationToken)).Any(r => r.IsEnabled);

    /// <summary>Removes what is left of accounts that no longer exist.</summary>
    public async Task PruneAsync(CancellationToken cancellationToken = default)
    {
        var existing = (await _accounts.GetAccountsAsync(cancellationToken)).SelectMany(a => a.Connections).Select(c => c.Id.ToString("N")).ToHashSet(StringComparer.Ordinal);
        foreach (var key in (await _settings.GetAllAsync(cancellationToken)).Keys.Where(k => k.StartsWith(SettingPrefix, StringComparison.Ordinal)).ToList())
        {
            if (!existing.Contains(key[(key.LastIndexOf('.') + 1)..]))
            {
                await _settings.SetAsync(key, null, cancellationToken);
            }
        }
    }

    public async Task ArrivedAsync(Guid connectionId, IReadOnlyCollection<MessageSummary> messages, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0 || !await HasRulesAsync(connectionId, cancellationToken))
        {
            return;
        }

        var now = _time.GetUtcNow();
        await ChangeStateAsync(connectionId, state =>
        {
            var handled = state.Handled.Where(h => h.PutBack || h.At < now - PutBackAfter).Select(h => h.MessageId).ToHashSet(StringComparer.Ordinal);
            var known = state.Pending.Select(p => p.RemoteId).ToHashSet(StringComparer.Ordinal);
            var fresh = messages
                .Where(m => m.Date >= state.Since - Tolerance && !known.Contains(m.RemoteId) && (Normal(m.MessageId) is not { } id || !handled.Contains(id)))
                .Select(m => new PendingMessage(m.RemoteId, 0)).ToList();
            return fresh.Count == 0 ? state : state with { Pending = [.. state.Pending, .. fresh] };
        }, cancellationToken);
    }

    public Task PutBackAsync(Guid connectionId, IReadOnlyCollection<MessageSummary> messages, CancellationToken cancellationToken = default) =>
        RememberAsync(connectionId, messages, putBack: true, cancellationToken);

    public async Task FolderRenamedAsync(Guid connectionId, string oldRemoteId, string newRemoteId, CancellationToken cancellationToken = default)
    {
        var rules = await GetRulesAsync(connectionId, cancellationToken);
        if (oldRemoteId != newRemoteId && rules.Any(r => r.MoveTo == oldRemoteId))
        {
            await SaveRulesAsync(connectionId, [.. rules.Select(r => r.MoveTo == oldRemoteId ? r with { MoveTo = newRemoteId } : r)], cancellationToken);
        }
    }

    public async Task RunAsync(ServiceConnection connection, MailFolder inbox, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(inbox);
        try
        {
            var rules = (await GetRulesAsync(connection.Id, cancellationToken)).Where(r => r.IsEnabled).ToList();
            if (rules.Count == 0)
            {
                return;
            }

            await _runGate.WaitAsync(cancellationToken);
            try
            {
                var pending = (await GetStateAsync(connection.Id, cancellationToken)).Pending;
                var failed = new HashSet<string>(StringComparer.Ordinal);
                var postponed = new HashSet<string>(StringComparer.Ordinal);
                if (pending.Count > 0)
                {
                    var messages = await FindAsync(inbox, [.. pending.Select(p => p.RemoteId)], cancellationToken);
                    await ApplyAsync(connection, inbox, messages, rules, forward: true, failed, postponed, cancellationToken);
                }

                await FinishAsync(connection.Id, [.. pending.Select(p => p.RemoteId)], failed, postponed, cancellationToken);
            }
            finally
            {
                _runGate.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // The sync itself goes on; what is pending is tried again with the next one.
            _logger.LogWarning(ex, "Applying the rules to new mail failed");
        }
    }

    /// <summary>How many messages now in the inbox the switched-on rules apply to.</summary>
    public async Task<int> CountMatchesAsync(ServiceConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (await _mail.FindFolderAsync(connection.Id, FolderRole.Inbox, cancellationToken) is not { } inbox)
        {
            return 0;
        }

        var rules = (await GetRulesAsync(connection.Id, cancellationToken)).Where(r => r.IsEnabled).ToList();
        var count = 0;
        foreach (var message in await _store.GetMessagesAsync(connection.Id, inbox.RemoteId, 0, int.MaxValue, cancellationToken))
        {
            count += await PlanAsync(connection, inbox, message, rules, forward: false, cancellationToken) is null ? 0 : 1;
        }

        return count;
    }

    /// <summary>
    /// "Jetzt anwenden": the rules for what is in the inbox already. Nothing is forwarded – old mail would go out in
    /// one batch.
    /// </summary>
    /// <returns>How many messages were handled, and how many failed.</returns>
    public async Task<(int Applied, int Failed)> ApplyNowAsync(ServiceConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (await _mail.FindFolderAsync(connection.Id, FolderRole.Inbox, cancellationToken) is not { } inbox)
        {
            return (0, 0);
        }

        var rules = (await GetRulesAsync(connection.Id, cancellationToken)).Where(r => r.IsEnabled).ToList();
        await _runGate.WaitAsync(cancellationToken);
        try
        {
            var messages = await _store.GetMessagesAsync(connection.Id, inbox.RemoteId, 0, int.MaxValue, cancellationToken);
            var failed = new HashSet<string>(StringComparer.Ordinal);
            var applied = await ApplyAsync(connection, inbox, messages, rules, forward: false, failed, [], cancellationToken);
            return (applied, failed.Count);
        }
        finally
        {
            _runGate.Release();
        }
    }

    private async Task<IReadOnlyList<MessageSummary>> FindAsync(MailFolder inbox, HashSet<string> remoteIds, CancellationToken cancellationToken)
    {
        // New mail is at the top; only after a long absence the whole folder is looked through.
        var take = Math.Max(500, remoteIds.Count * 2);
        var found = (await _store.GetMessagesAsync(inbox.ConnectionId, inbox.RemoteId, 0, take, cancellationToken)).Where(m => remoteIds.Contains(m.RemoteId)).ToList();
        return found.Count == remoteIds.Count
            ? found
            : [.. (await _store.GetMessagesAsync(inbox.ConnectionId, inbox.RemoteId, 0, int.MaxValue, cancellationToken)).Where(m => remoteIds.Contains(m.RemoteId))];
    }

    private sealed record Plan(MessageSummary Message, bool MarkRead, bool Flag, IReadOnlyList<string> Tags, IReadOnlyList<string> ForwardTo, bool Delete, string? MoveTo);

    /// <summary>What the rules want for one message; null: no rule applies. The first rule that moves or deletes decides where it goes.</summary>
    private async Task<Plan?> PlanAsync(ServiceConnection connection, MailFolder inbox, MessageSummary message, IReadOnlyList<ServerRule> rules, bool forward, CancellationToken cancellationToken)
    {
        string? text = null;
        Plan? plan = null;
        foreach (var rule in rules)
        {
            if (rule.Conditions.Count == 0 || !rule.Conditions.Where(c => c.Field != RuleField.Body).All(c => Matches(c, message)))
            {
                continue;
            }

            var body = rule.Conditions.Where(c => c.Field == RuleField.Body).ToList();
            if (body.Count > 0)
            {
                // Only now, and once: the whole message has to be fetched for it. An encrypted one has no text to look at.
                text ??= message.Security.HasFlag(MessageSecurity.Encrypted)
                    ? string.Empty
                    : MessageComposer.PlainTextOf(await _mail.GetMessageAsync(connection, inbox, message.RemoteId, cancellationToken));
                if (!body.All(c => text.Contains(c.Value, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
            }

            plan ??= new Plan(message, false, false, [], [], false, null);
            var placed = plan.Delete || plan.MoveTo is not null;
            plan = plan with
            {
                MarkRead = plan.MarkRead || rule.MarkRead,
                Flag = plan.Flag || rule.Flag,
                Tags = rule.Tag is { } tag ? [.. plan.Tags.Append(tag).Distinct(StringComparer.OrdinalIgnoreCase)] : plan.Tags,
                ForwardTo = forward && rule.ForwardTo is { } to
                    ? [.. plan.ForwardTo.Concat(Addresses(to)).Distinct(StringComparer.OrdinalIgnoreCase)]
                    : plan.ForwardTo,
                Delete = plan.Delete || (!placed && rule.Delete),
                MoveTo = plan.MoveTo ?? (placed || rule.Delete ? null : rule.MoveTo),
            };
            if (rule.Stop)
            {
                break;
            }
        }

        return plan;
    }

    private static bool Matches(RuleCondition condition, MessageSummary message)
    {
        if (string.IsNullOrWhiteSpace(condition.Value))
        {
            return false;
        }

        return condition.Field switch
        {
            RuleField.From => message.From is { } from && In(from),
            RuleField.Recipient => message.To.Concat(message.Cc ?? []).Any(In),
            RuleField.Subject => message.Subject.Contains(condition.Value, StringComparison.OrdinalIgnoreCase),
            _ => false,
        };

        bool In(MailAddress address) => address.Address.Contains(condition.Value, StringComparison.OrdinalIgnoreCase)
                                        || (address.Name?.Contains(condition.Value, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    /// <returns>How many messages were handled (without the failed ones).</returns>
    private async Task<int> ApplyAsync(ServiceConnection connection, MailFolder inbox, IReadOnlyList<MessageSummary> messages, IReadOnlyList<ServerRule> rules, bool forward, HashSet<string> failed, HashSet<string> postponed, CancellationToken cancellationToken)
    {
        var plans = new List<Plan>();
        foreach (var message in messages)
        {
            await TryAsync([message.RemoteId], async () =>
            {
                if (await PlanAsync(connection, inbox, message, rules, forward, cancellationToken) is { } plan)
                {
                    plans.Add(plan);
                }
            });
        }

        if (plans.Count == 0)
        {
            return 0;
        }

        _logger.LogInformation("Rules apply to {Count} messages", plans.Count);
        await RememberAsync(connection.Id, [.. plans.Select(p => p.Message)], putBack: false, cancellationToken);

        // Forwarding first, while the message is in the inbox; whatever fails leaves it there for the next try.
        foreach (var plan in plans.Where(p => p.ForwardTo.Count > 0))
        {
            await TryAsync([plan.Message.RemoteId], async () =>
            {
                if (!await ForwardAsync(connection, inbox, plan, cancellationToken))
                {
                    postponed.Add(plan.Message.RemoteId);
                }
            });
        }

        await EachAsync(p => p.MarkRead && !p.Message.Flags.HasFlag(MessageFlags.Seen), ids => _mail.SetFlagsAsync(connection, inbox, ids, MessageFlags.Seen, add: true, cancellationToken));
        await EachAsync(p => p.Flag && !p.Message.Flags.HasFlag(MessageFlags.Flagged), ids => _mail.SetFlagsAsync(connection, inbox, ids, MessageFlags.Flagged, add: true, cancellationToken));

        if (plans.Any(p => p.Tags.Count > 0) && await _mail.SupportsTagsAsync(connection))
        {
            foreach (var tag in (await _tags.GetAllAsync(cancellationToken)).Where(t => plans.Any(p => p.Tags.Contains(t.Keyword, StringComparer.OrdinalIgnoreCase))))
            {
                await EachAsync(p => p.Tags.Contains(tag.Keyword, StringComparer.OrdinalIgnoreCase), ids => _mail.SetTagAsync(connection, inbox, ids, tag, add: true, cancellationToken));
            }
        }

        var folders = await _mail.GetFoldersAsync(connection.Id, cancellationToken);
        var changed = new List<MailFolder>();
        if (folders.FirstOrDefault(f => f.Role == FolderRole.Trash) is { } trash)
        {
            if (await EachAsync(p => p.Delete, ids => _mail.MoveAsync(connection, inbox, ids, trash, cancellationToken)))
            {
                changed.Add(trash);
            }
        }
        else if (plans.Any(p => p.Delete))
        {
            _logger.LogWarning("A rule wants to delete, but the account has no trash: the messages stay"); // never for good
        }

        foreach (var target in plans.Where(p => p.MoveTo is not null).Select(p => p.MoveTo!).Distinct(StringComparer.Ordinal).ToList())
        {
            if (target == inbox.RemoteId)
            {
                continue;
            }

            if (folders.FirstOrDefault(f => f.RemoteId == target) is not { } folder)
            {
                _logger.LogWarning("The folder of a rule no longer exists: the messages stay in the inbox");
                continue;
            }

            if (await EachAsync(p => p.MoveTo == target, ids => _mail.MoveAsync(connection, inbox, ids, folder, cancellationToken)))
            {
                changed.Add(folder);
            }
        }

        if (changed.Count > 0)
        {
            FoldersChanged?.Invoke(this, [inbox, .. changed]);
        }

        return plans.Count(p => !failed.Contains(p.Message.RemoteId));

        async Task<bool> EachAsync(Func<Plan, bool> wanted, Func<IReadOnlyCollection<string>, Task> action)
        {
            var ids = plans.Where(p => wanted(p) && !failed.Contains(p.Message.RemoteId) && !postponed.Contains(p.Message.RemoteId)).Select(p => p.Message.RemoteId).ToList();
            return ids.Count > 0 && await TryAsync(ids, () => action(ids));
        }

        async Task<bool> TryAsync(IReadOnlyCollection<string> ids, Func<Task> action)
        {
            try
            {
                await action();
                return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "A rule could not be carried out for {Count} messages", ids.Count);
                failed.UnionWith(ids);
                return false;
            }
        }
    }

    /// <returns>False: too many in the last hour (a loop?) – later.</returns>
    private async Task<bool> ForwardAsync(ServiceConnection connection, MailFolder inbox, Plan plan, CancellationToken cancellationToken)
    {
        var account = (await _accounts.GetAccountsAsync(cancellationToken)).FirstOrDefault(a => a.Connections.Any(c => c.Id == connection.Id));
        if (account?.EmailAddress is not { } own)
        {
            return true;
        }

        var original = await _mail.GetMessageAsync(connection, inbox, plan.Message.RemoteId, cancellationToken);
        if (IsLoop(original, own))
        {
            _logger.LogInformation("Not forwarded by a rule: an automatic reply or a mail this account forwarded before");
            return true;
        }

        var key = Normal(plan.Message.MessageId) ?? plan.Message.RemoteId;
        foreach (var to in plan.ForwardTo.Where(to => account.Identities.All(i => !string.Equals(i.Email, to, StringComparison.OrdinalIgnoreCase))))
        {
            var entry = to.ToLowerInvariant() + "|" + key;
            if ((await GetStateAsync(connection.Id, cancellationToken)).Forwarded.Contains(entry))
            {
                continue;
            }

            var now = _time.GetUtcNow();
            while (_forwards.TryPeek(out var first) && first < now.AddHours(-1))
            {
                _forwards.Dequeue();
            }

            if (_forwards.Count >= MaxForwardsPerHour)
            {
                _logger.LogWarning("Rules forwarded {Count} messages within an hour: the rest follows later", _forwards.Count);
                return false;
            }

            // Noted before it goes out: should Neruna end right after sending, it is not sent again.
            await ChangeStateAsync(connection.Id, s => s with { Forwarded = Last(s.Forwarded.Append(entry)) }, cancellationToken);
            try
            {
                await _mail.SendAsync(connection, BuildForward(original, new MailboxAddress(account.DisplayName, own), to), cancellationToken);
            }
            catch
            {
                await ChangeStateAsync(connection.Id, s => s with { Forwarded = [.. s.Forwarded.Where(f => f != entry)] }, CancellationToken.None);
                throw;
            }

            _forwards.Enqueue(now);
        }

        return true;
    }

    // Automatic replies (out of office, failed delivery) are not passed on, nor what this account forwarded already.
    private static bool IsLoop(MimeMessage message, string own) =>
        message.Headers.Any(h => h.Field.Equals("X-Loop", StringComparison.OrdinalIgnoreCase) && h.Value.Trim().Equals(own, StringComparison.OrdinalIgnoreCase))
        || (message.Headers["Auto-Submitted"] is { } auto && auto.TrimStart().StartsWith("auto-replied", StringComparison.OrdinalIgnoreCase));

    private static MimeMessage BuildForward(MimeMessage original, MailboxAddress from, string to)
    {
        // Encrypted or signed: unchanged as attachment, the recipient's program can open it (or not) as it is.
        var secured = original.Body is MimeKit.Cryptography.MultipartEncrypted or MimeKit.Cryptography.MultipartSigned or MimeKit.Cryptography.ApplicationPkcs7Mime;
        var draft = secured ? MessageComposer.ForwardAsAttachments([original]) : MessageComposer.Forward(original);
        var message = MessageComposer.Build(from, draft with { To = to }, []);
        message.Headers.Add("Auto-Submitted", "auto-forwarded");
        foreach (var earlier in original.Headers.Where(h => h.Field.Equals("X-Loop", StringComparison.OrdinalIgnoreCase)))
        {
            message.Headers.Add("X-Loop", earlier.Value);
        }

        message.Headers.Add("X-Loop", from.Address);
        return message;
    }

    private static string[] Addresses(string list) =>
        list.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // ---- What is still to do and what was done -----------------------------------------------------------------------

    private sealed record PendingMessage(string RemoteId, int Attempts);

    private sealed record HandledMessage(string MessageId, DateTimeOffset At, bool PutBack);

    /// <param name="Since">The last run: mail older than this is not new.</param>
    private sealed record State(DateTimeOffset Since, IReadOnlyList<PendingMessage> Pending, IReadOnlyList<HandledMessage> Handled, IReadOnlyList<string> Forwarded);

    private async Task FinishAsync(Guid connectionId, HashSet<string> done, HashSet<string> failed, HashSet<string> postponed, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        await ChangeStateAsync(connectionId, state => state with
        {
            Since = now - state.Since > TimeSpan.FromHours(1) ? now : state.Since,
            Pending = done.Count == 0 ? state.Pending : [.. state.Pending
                .Select(p => failed.Contains(p.RemoteId) ? p with { Attempts = p.Attempts + 1 } : p)
                .Where(p => !done.Contains(p.RemoteId) || postponed.Contains(p.RemoteId) || (failed.Contains(p.RemoteId) && p.Attempts < MaxAttempts))],
        }, cancellationToken);
    }

    private async Task RememberAsync(Guid connectionId, IReadOnlyCollection<MessageSummary> messages, bool putBack, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var ids = messages.Select(m => Normal(m.MessageId)).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count > 0)
        {
            await ChangeStateAsync(connectionId, state => state with
            {
                Handled = Last(state.Handled.Where(h => !ids.Contains(h.MessageId)).Concat(ids.Select(id => new HandledMessage(id, now, putBack)))),
            }, cancellationToken);
        }
    }

    private async Task ChangeStateAsync(Guid connectionId, Func<State, State> change, CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken);
        try
        {
            var before = await GetStateAsync(connectionId, cancellationToken);
            var after = change(before);
            if (after != before)
            {
                await _settings.SetAsync(StateKey(connectionId), JsonSerializer.Serialize(after, Json), cancellationToken);
            }
        }
        finally
        {
            _stateGate.Release();
        }
    }

    private async Task<State> GetStateAsync(Guid connectionId, CancellationToken cancellationToken) =>
        Read<State>(await _settings.GetAsync(StateKey(connectionId), cancellationToken)) ?? new State(_time.GetUtcNow(), [], [], []);

    private static IReadOnlyList<T> Last<T>(IEnumerable<T> items) => [.. items.TakeLast(MaxRemembered)];

    private static string? Normal(string? messageId) => messageId?.Trim('<', '>', ' ') is { Length: > 0 } id ? id : null;

    private static string RulesKey(Guid connectionId) => SettingPrefix + connectionId.ToString("N");

    private static string StateKey(Guid connectionId) => StatePrefix + connectionId.ToString("N");

    private static T? Read<T>(string? json) where T : class
    {
        try
        {
            return json is null ? null : JsonSerializer.Deserialize<T>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
