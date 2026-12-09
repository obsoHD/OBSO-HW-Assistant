using System.Windows;

namespace ObsoHwAssistant.Core;

/// <summary>
/// One feature of the app (monitoring, CPU control, lighting, Discord…). Each module can be turned
/// on and off in Settings → Features; when off it holds no resources, runs no work and shows no page.
///
/// To add a feature: subclass this, register it in <see cref="AppController"/>'s module list, and
/// give it a page if it needs one. See docs/architecture.md.
/// </summary>
public abstract class AppModule : IDisposable
{
    protected AppModule(AppController app) => App = app;

    protected AppController App { get; }

    /// <summary>Stable id, used as the settings key. Never change it once shipped.</summary>
    public abstract string Id { get; }
    public abstract string Name { get; }
    /// <summary>One line for the Features list.</summary>
    public abstract string Description { get; }
    /// <summary>Default for new installs.</summary>
    public virtual bool EnabledByDefault => true;
    /// <summary>
    /// Extras are niche features (CPU power modes, Discord status) listed apart from the core ones in
    /// Settings → Features. They're normally off by default.
    /// </summary>
    public virtual bool IsExtra => false;

    public bool IsRunning { get; private set; }

    internal void SetRunning(bool on)
    {
        if (on == IsRunning) return;
        if (on) OnStart(); else OnStop();
        IsRunning = on;
    }

    /// <summary>Acquire resources (drivers, connections). Called on the UI thread.</summary>
    protected virtual void OnStart() { }
    /// <summary>Release everything <see cref="OnStart"/> took. Called on the UI thread.</summary>
    protected virtual void OnStop() { }

    /// <summary>Background part of a tick (worker thread): slow reads go here.</summary>
    public virtual void CollectInBackground() { }
    /// <summary>UI-thread part of a tick, after every module's background part has finished.</summary>
    public virtual void OnTick() { }

    /// <summary>The module's page, or null for a module without one. Created once and reused.</summary>
    public virtual FrameworkElement? CreatePage() => null;

    public void Dispose()
    {
        SetRunning(false);
        GC.SuppressFinalize(this);
    }
}
