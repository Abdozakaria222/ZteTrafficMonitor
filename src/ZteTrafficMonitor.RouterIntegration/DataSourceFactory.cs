using ZteTrafficMonitor.Core.Security;
using ZteTrafficMonitor.Core.Settings;
using ZteTrafficMonitor.Core.Sources;
using ZteTrafficMonitor.RouterIntegration.Local;
using ZteTrafficMonitor.RouterIntegration.Snmp;
using ZteTrafficMonitor.RouterIntegration.Upnp;
using ZteTrafficMonitor.RouterIntegration.Zte;

namespace ZteTrafficMonitor.RouterIntegration;

/// <summary>Builds the set of real data sources from the user's settings.</summary>
public static class DataSourceFactory
{
    public static List<IDataSource> CreateReal(
        AppSettings settings,
        Func<RouterCredentials?> credentials,
        Func<string, string?> loadValue,
        Action<string, string> saveValue,
        Func<string?>? credentialProblem = null)
    {
        var r = settings.Router;
        var timeout = TimeSpan.FromSeconds(r.RequestTimeoutSeconds);
        var list = new List<IDataSource>();

        if (r.EnableWebInterface)
        {
            var options = new ZteSessionOptions
            {
                Host = r.Host,
                UseHttps = r.UseHttps,
                AcceptSelfSignedCertificate = r.AcceptSelfSignedCertificate,
                PinnedCertificateSha256 = r.PinnedCertificateSha256,
                Timeout = timeout,
            };
            list.Add(new ZteWebSource(
                options,
                credentials,
                () => ZteProfile.FromJson(loadValue(ZteProfile.SettingsKey)),
                profile => saveValue(ZteProfile.SettingsKey, profile.ToJson()),
                r.ReleaseSessionAfterEachPoll,
                credentialProblem));
        }

        if (r.EnableUpnp)
        {
            list.Add(new UpnpSource(r.Host, timeout, () => loadValue(UpnpSource.CachedLocationKey), l => saveValue(UpnpSource.CachedLocationKey, l)));
        }

        if (r.EnableSnmp)
        {
            list.Add(new SnmpSource(r.Host, r.SnmpPort, r.SnmpCommunity, TimeSpan.FromSeconds(3)));
        }

        if (r.EnableLocalAdapter)
        {
            list.Add(new LocalAdapterSource(r.Host));
        }

        return list;
    }
}
