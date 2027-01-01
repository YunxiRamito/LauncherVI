namespace LauncherVI;

// Only settings consumers depend on a successful document read.
internal static class SettingsReload
{
    internal static void ChangeLanguage(ModuleManager modules, Func<bool> save, Action rejected,
        Func<bool> language, Action caption, Action labels, Action greeting, Action presence,
        Action configuration, Action appearance, Action ports, Action dashboard, Action plugins, Action widgets)
    {
        bool saved = false;
        if (!modules.Core.TryRun("language.commit", () => saved = save()) || !saved)
        {
            modules.Core.TryRun("language.rejected", rejected);
            return;
        }
        bool changed = false;
        if (!modules.Core.TryRun("language.apply", () => changed = language()) || !changed) return;
        modules.Theme.TryRun("language.caption", caption);
        modules.Core.TryRun("language.labels", labels);
        modules.Account.TryRun("language.greeting", greeting);
        modules.Account.TryRun("language.presence", presence);
        modules.Core.TryRun("language.configuration", configuration);
        modules.Theme.TryRun("language.appearance", appearance);
        modules.Repository.TryRun("language.ports", ports);
        modules.Widgets.TryRun("language.dashboard", dashboard);
        modules.Plugin.TryRun("language.plugins", plugins);
        modules.Widgets.TryRun("language.widgets", widgets);
    }

    internal static bool Run(ModuleManager modules, Action load, Action routes, Action theme,
        Func<bool> language, Action caption, Action labels, Action configuration,
        Action plugins, Action widgets, Action appearance, Action repositories,
        Action schedule, Action concurrency, Action updates)
    {
        bool loaded = modules.Core.TryRun("reload.settings", load);
        bool ok = modules.Connection.TryRun("reload.routes", routes);
        bool themed = modules.Theme.TryRun("reload.theme", theme);
        if (!loaded)
        {
            if (themed) modules.Theme.TryRun("reload.appearance", appearance);
            return false;
        }

        bool changed = false;
        ok &= modules.Core.TryRun("reload.language", () => changed = language());
        if (changed)
        {
            ok &= modules.Theme.TryRun("reload.caption", caption);
            ok &= modules.Core.TryRun("reload.labels", labels);
            ok &= modules.Core.TryRun("reload.configuration", configuration);
            ok &= modules.Plugin.TryRun("reload.plugins", plugins);
            ok &= modules.Widgets.TryRun("reload.widgets", widgets);
        }
        if (themed) ok &= modules.Theme.TryRun("reload.appearance", appearance);
        ok &= modules.Repository.TryRun("reload.repositories", repositories);
        ok &= modules.Repository.TryRun("reload.schedule", schedule);
        ok &= modules.Update.TryRun("reload.concurrency", concurrency);
        ok &= modules.Update.TryRun("reload.updates", updates);
        return themed && ok && !modules.Stopping;
    }
}
