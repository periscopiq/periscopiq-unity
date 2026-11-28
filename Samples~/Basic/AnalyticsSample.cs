#if UNITY_2022_3_OR_NEWER
using System;
using System.Threading.Tasks;
using PeriscopIQ.Unity;
using UnityEngine;

public sealed class AnalyticsSample : MonoBehaviour
{
    [SerializeField] private string appId = "app_REPLACE_WITH_APP_ID";
    [SerializeField] private string ingestKey = "REPLACE_WITH_PUBLIC_INGEST_KEY";
    [SerializeField] private string appVersion = "1.0.0";
    [SerializeField] private string platform = "other";
    [SerializeField] private int osMajor;
    [SerializeField] private string locale = "en-US";

    private PeriscopIQ.Unity.PeriscopIQ analytics;

    private async void Start()
    {
        analytics = new PeriscopIQ.Unity.PeriscopIQ(new AnalyticsOptions
        {
            AppId = appId,
            IngestKey = ingestKey,
            AppVersion = appVersion,
            Platform = platform,
            OsMajor = osMajor,
            DeviceClass = "desktop",
            Locale = locale,
            Environment = "debug"
        });
        analytics.LevelView("game.level.one");
        analytics.Progression("tutorial.completed");
        analytics.FunnelStep("onboarding", "complete");
        await analytics.FlushAsync();
    }

    private async void OnApplicationPause(bool paused)
    {
        if (paused && analytics != null) await analytics.FlushAsync();
    }

    private void OnDestroy()
    {
        analytics?.Dispose();
    }
}
#endif
