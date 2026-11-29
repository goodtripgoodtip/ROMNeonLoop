namespace GameInstaller;

public sealed partial class InstallerService
{
    private sealed record UpgradeFirewallPlan(InstallerNetworkChoice Choice, InstallerFirewallRule[] Added,
        InstallerFirewallRule[] Removed, InstallerFirewallRule[] Final);

    private async Task PublishInstalledGenerationAsync(InstallReceipt next, InstallRequest request, IInstallerInteraction? interaction,
        InstallState state, InstallerEvents events, CancellationToken token)
    {
        if (definition.Managed is null || platform is null)
        {
            token.ThrowIfCancellationRequested();
            store.WriteState(state);
            return;
        }

        WindowsInstallState? saved = store.ReadWindows();
        WindowsInstallState previous = saved ?? new WindowsInstallState(null, InstallerNetworkChoice.Unchanged, []);
        InstallerRegistration registration = await ReviewRegistrationAsync(request, previous, interaction, token).ConfigureAwait(false);
        UpgradeFirewallPlan firewall = await ReviewUpgradeFirewallAsync(next, request.Network, previous, interaction, token).ConfigureAwait(false);
        var pending = previous with { Registration = registration, Rules = previous.Rules.Union(firewall.Added).ToArray() };
        bool registered = false;
        bool published = false;
        bool firewallStarted = false;
        async Task Publish(CancellationToken publishToken)
        {
            if (published)
                throw new InvalidOperationException("The upgrade was already published.");
            publishToken.ThrowIfCancellationRequested();
            store.WriteWindows(pending);
            firewallStarted = firewall.Added.Length != 0 || firewall.Removed.Length != 0;
            await ApplyUpgradeRulesAsync(registration, firewall.Added, InstallerNetworkChoice.BlockOutbound, publishToken).ConfigureAwait(false);
            await ApplyUpgradeRulesAsync(registration, firewall.Removed, InstallerNetworkChoice.Allow, publishToken).ConfigureAwait(false);
            store.WriteWindows(pending with { Network = firewall.Choice, Rules = firewall.Final });
            store.WriteState(state);
            published = true;
        }

        try
        {
            if (platform is IInstallerUpgradePlatform transactional)
                await transactional.RegisterUpgradeAsync(registration, Publish, token).ConfigureAwait(false);
            else
            {
                registered = true;
                await platform.RegisterAsync(registration, token).ConfigureAwait(false);
                await Publish(token).ConfigureAwait(false);
            }
            if (!published)
                throw new InvalidOperationException("The platform adapter did not publish the upgraded installation.");
        }
        catch (Exception error)
        {
            if (published)
            {
                events.Log("Upgrade", $"The upgrade is active. Final Windows cleanup reported: {error.Message}", InstallerLogLevel.Warning);
                return;
            }
            List<Exception> failures = [error];
            if (firewallStarted)
            {
                try
                {
                    store.WriteWindows(pending);
                    await ApplyUpgradeRulesAsync(registration, firewall.Removed, InstallerNetworkChoice.BlockOutbound, CancellationToken.None).ConfigureAwait(false);
                    await ApplyUpgradeRulesAsync(registration, firewall.Added, InstallerNetworkChoice.Allow, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception restore) { failures.Add(restore); }
            }
            if (registered)
            {
                try
                {
                    if (previous.Registration is { } prior)
                        await platform.RegisterAsync(prior, CancellationToken.None).ConfigureAwait(false);
                    else
                    {
                        platform.RemoveShortcuts(registration);
                        await platform.RemoveRegistrationAsync(registration, CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch (Exception restore) { failures.Add(restore); }
            }
            if (failures.Count == 1)
            {
                if (saved is null)
                    store.DeleteWindows();
                else
                    store.WriteWindows(saved);
                throw;
            }
            throw new AggregateException("The old game remains active. Setup could not restore every Windows change.", failures);
        }
    }

    private async Task<UpgradeFirewallPlan> ReviewUpgradeFirewallAsync(InstallReceipt next, InstallerNetworkChoice requested,
        WindowsInstallState previous, IInstallerInteraction? interaction, CancellationToken token)
    {
        InstallerNetworkChoice choice = requested == InstallerNetworkChoice.Unchanged ? previous.Network : requested;
        if (choice == InstallerNetworkChoice.BlockOutbound && !HasPrivateNetwork)
            throw new InvalidOperationException("The upgrade needs private network targets to preserve the existing firewall choice.");
        InstallerFirewallRule[] added = [];
        InstallerFirewallRule[] removed = [];
        InstallerFirewallRule[] final = previous.Rules;
        if (choice == InstallerNetworkChoice.BlockOutbound)
        {
            InstallerFirewallRule[] targets = RulesFor(next);
            added = platform!.FindPolicyChanges(targets, InstallerNetworkChoice.BlockOutbound).ToArray();
            if (platform.FindPolicyChanges(added, InstallerNetworkChoice.Allow).Count > 0)
                throw new InvalidOperationException("An existing outbound rule for the upgraded copy was changed outside setup. Review Windows privacy before upgrading.");
            final = previous.Rules.Union(targets).ToArray();
        }
        else if (requested == InstallerNetworkChoice.Allow)
        {
            removed = platform!.FindPolicyChanges(previous.Rules, InstallerNetworkChoice.Allow).ToArray();
            if (platform.FindPolicyChanges(removed, InstallerNetworkChoice.BlockOutbound).Count > 0)
                throw new InvalidOperationException("An existing outbound rule was changed outside setup. Review Windows privacy before upgrading.");
            final = [];
        }
        InstallReviewAction[] changes = added.Select(rule => new InstallReviewAction("Add outbound block", rule.Description))
            .Concat(removed.Select(rule => new InstallReviewAction("Remove outbound block", rule.Description))).ToArray();
        if (changes.Length > 0 && !await ApproveChangesAsync(interaction, changes, token).ConfigureAwait(false))
            throw new OperationCanceledException("Network changes were declined. The current version is still installed.", token);
        return new UpgradeFirewallPlan(choice, added, removed, final);
    }

    private Task ApplyUpgradeRulesAsync(InstallerRegistration registration, InstallerFirewallRule[] rules,
        InstallerNetworkChoice choice, CancellationToken token)
    {
        if (rules.Length == 0)
            return Task.CompletedTask;
        IReadOnlyList<InstallerFirewallRule> pending = platform!.FindPolicyChanges(rules, choice);
        return pending.Count > 0 ? platform.ApplyPolicyAsync(registration, pending, choice, token) : Task.CompletedTask;
    }
}
