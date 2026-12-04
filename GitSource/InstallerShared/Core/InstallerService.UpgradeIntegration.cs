namespace GameInstaller;

public sealed partial class InstallerService
{
    private async Task PublishInstalledGenerationAsync(InstallRequest request, IInstallerInteraction? interaction,
        InstallState state, InstallerEvents events, CancellationToken token)
    {
        if (definition.Managed is null || platform is null)
        {
            token.ThrowIfCancellationRequested();
            store.WriteState(state);
            return;
        }

        WindowsInstallState? saved = store.ReadWindows();
        WindowsInstallState previous = saved ?? new WindowsInstallState(null);
        InstallerRegistration registration = await ReviewRegistrationAsync(request, previous, interaction, token).ConfigureAwait(false);
        bool registered = false;
        bool published = false;
        Task Publish(CancellationToken publishToken)
        {
            if (published)
                throw new InvalidOperationException("The upgrade was already published.");
            publishToken.ThrowIfCancellationRequested();
            store.WriteWindows(new WindowsInstallState(registration));
            store.WriteState(state);
            published = true;
            return Task.CompletedTask;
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
}
