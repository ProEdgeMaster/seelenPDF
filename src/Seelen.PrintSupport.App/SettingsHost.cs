using Windows.Foundation;

namespace Seelen.PrintSupport.App;

/// <summary>Owns the activation deferral and guarantees it is completed exactly once.</summary>
public sealed class SettingsHost(Deferral? deferral)
{
    private Deferral? _deferral = deferral;

    public void Complete() => Interlocked.Exchange(ref _deferral, null)?.Complete();
}
