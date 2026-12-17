using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Neruna.Core;
using Neruna.Core.Accounts;
using Neruna.Core.Mail;
using static Neruna.Core.Localization.Texts;

namespace Neruna.Desktop.ViewModels;

/// <summary>
/// Einstellungen → Regeln: the mail accounts on the left (with how many rules each has), the rules of the chosen one on
/// the right – those the server applies to new mail and, below, those Neruna applies itself on this device.
/// </summary>
internal sealed partial class ServerRulesPageViewModel(IAccountStore accounts, MailController mail, LocalRuleService localRules, MailTagService tags) : ViewModelBase
{
    public ObservableCollection<RulesAccountItem> Accounts { get; } = [];

    public bool HasAccounts => Accounts.Count > 0;

    [ObservableProperty]
    public partial RulesAccountItem? SelectedAccount { get; set; }

    /// <summary>The rules of the chosen account (the same editor as before, on the page).</summary>
    [ObservableProperty]
    public partial ServerRulesViewModel? Current { get; set; }

    /// <summary>"Regeln in Neruna" of the chosen account.</summary>
    [ObservableProperty]
    public partial ServerRulesViewModel? Local { get; set; }

    /// <summary>Unsaved changes: the account stays until they are saved or discarded.</summary>
    public bool CanSwitch => Current is not { IsDirty: true } && Local is not { IsDirty: true };

    private Guid? _wanted;
    private bool _loading;

    /// <summary>Opens the page on this account (from the folder list's "Serverregeln …" or an account card).</summary>
    public async Task ShowAsync(Guid accountId)
    {
        _wanted = accountId;
        await LoadAsync();
    }

    public async Task LoadAsync()
    {
        if (!CanSwitch)
        {
            return; // keep the editor with its changes
        }

        await localRules.PruneAsync();
        _loading = true;
        try
        {
            Accounts.Clear();
            foreach (var account in await accounts.GetAccountsAsync())
            {
                if (account.ConnectionsOf(ServiceKind.Mail).FirstOrDefault() is { } connection
                    && connection.ProviderId != Neruna.Core.Providers.ProviderIds.Pst)
                {
                    Accounts.Add(new RulesAccountItem(account, connection));
                }
            }

            OnPropertyChanged(nameof(HasAccounts));
        }
        finally
        {
            _loading = false;
        }

        SelectedAccount = Accounts.FirstOrDefault(a => a.Account.Id == _wanted) ?? Accounts.FirstOrDefault();
        _wanted = null;

        // The counters: every server asked at once (the chosen account's comes with its rules).
        foreach (var item in Accounts.Where(a => a != SelectedAccount))
        {
            _ = CountAsync(item);
        }
    }

    private async Task CountAsync(RulesAccountItem item)
    {
        item.ShowLocal((await localRules.GetRulesAsync(item.Connection.Id)).Count);
        try
        {
            var set = await Task.Run(() => mail.GetServerRulesAsync(item.Connection));
            item.Show(set.Rules.Count + set.Others.Count, null);
        }
        catch (Exception ex) when (ex is ServerRulesUnavailableException or HttpRequestException or IOException or InvalidOperationException)
        {
            item.Show(null, ex.Message);
        }
    }

    partial void OnSelectedAccountChanged(RulesAccountItem? value)
    {
        if (_loading)
        {
            return;
        }

        if (Current is not null)
        {
            Current.PropertyChanged -= OnCurrentChanged;
        }

        if (Local is not null)
        {
            Local.PropertyChanged -= OnCurrentChanged;
        }

        Current = value is null ? null : new ServerRulesViewModel(mail, value.Account, value.Connection) { IsEmbedded = true };
        Local = value is null ? null : new ServerRulesViewModel(mail, value.Account, value.Connection, localRules, tags) { IsEmbedded = true };
        if (Local is { } own && value is not null)
        {
            own.PropertyChanged += OnCurrentChanged;
            own.Rules.CollectionChanged += (_, _) => value.ShowLocal(own.Count);
            _ = own.LoadAsync();
        }

        if (Current is { } rules && value is not null)
        {
            rules.PropertyChanged += OnCurrentChanged;
            rules.Rules.CollectionChanged += (_, _) => value.Show(rules.Count, null);
            _ = LoadCurrentAsync(rules, value);
        }

        OnPropertyChanged(nameof(CanSwitch));
    }

    private async Task LoadCurrentAsync(ServerRulesViewModel rules, RulesAccountItem item)
    {
        await rules.LoadAsync();
        item.Show(rules.Error is null ? rules.Count : null, rules.Error);
        if (Current == rules && Local is { } own)
        {
            own.ServerHasRules = rules.IsLoaded;
        }
    }

    private void OnCurrentChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ServerRulesViewModel.IsDirty))
        {
            OnPropertyChanged(nameof(CanSwitch));
        }
    }
}

/// <summary>An account on the left of Einstellungen → Regeln, with its number of rules.</summary>
internal sealed partial class RulesAccountItem(Account account, ServiceConnection connection) : ObservableObject
{
    public Account Account { get; } = account;

    public ServiceConnection Connection { get; } = connection;

    public string Title => Account.Title;

    private int _local;
    private int? _server;
    private bool _asked;

    /// <summary>The server's and Neruna's own rules together: "3", "…" while asking.</summary>
    [ObservableProperty]
    public partial string CountText { get; set; } = "…";

    [ObservableProperty]
    public partial string? Problem { get; set; }

    internal void Show(int? count, string? problem)
    {
        (_server, _asked) = (count, true);
        Update();
        Problem = count is null ? problem ?? T("Keine Serverregeln möglich") : null;
    }
    internal void ShowLocal(int count)
    {
        _local = count;
        Update();
    }

    private void Update() =>
        CountText = _asked ? ((_server ?? 0) + _local).ToString(System.Globalization.CultureInfo.CurrentCulture) : "…";
}
