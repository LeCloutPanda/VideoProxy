using FrooxEngine.UIX;
using FrooxEngine;
using HarmonyLib;
using ResoniteModLoader;
using System;
using System.Threading.Tasks;
using Elements.Core;
using SkyFrost.Base;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Collections.Generic;

public class VideoProxy : ResoniteMod
{
    public const string VersionString = "1.5.0";

    public enum Resolution
    {
        Q480P,
        Q720P,
        Q1080P,
        Q1440P,
        Q2160P,
        QBest
    }

    public enum ProxyLocation
    {
        Australia,
        NorthAmerica,
        CUSTOM
    }

    public override string Author => "LeCloutPanda & Sveken";
    public override string Name => "Video Proxy";
    public override string Version => VersionString;
    public override string Link => "https://github.com/LeCloutPanda/VideoProxy";
    private static string youtubeIdRegex = @"(.*?)(^|\/|v=)([a-z0-9_-]{11})(.*)?";

    private const string AustraliaServer = "https://ntau1.sveken.com";
    private const string NorthAmericaServer = "https://ntna1.sveken.com";

    // ConnectTimeout only covers reaching the server. Timeout covers the whole request, and is
    // longer because the server can take a while to look a video up once it has been reached.
    private static readonly HttpClient client = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(5) })
    {
        Timeout = TimeSpan.FromSeconds(60)
    };

    public static ModConfiguration config;
    [AutoRegisterConfigKey] private static ModConfigurationKey<bool> ENABLED = new ModConfigurationKey<bool>("enabledToggle", "Generate option to use VideoProxy when importing a video", () => true);
    [AutoRegisterConfigKey] private static ModConfigurationKey<ProxyLocation> PROXY_LOCATION = new ModConfigurationKey<ProxyLocation>("serverRegion", "Proxy Server Region", () => ProxyLocation.NorthAmerica);
    [AutoRegisterConfigKey] private static ModConfigurationKey<string> PROXY_URI = new ModConfigurationKey<string>("serverAddress", "Proxy Server address(Used when ServerRegion is set to CUSTOM)", () => "http://127.0.0.1:8080/");
    [AutoRegisterConfigKey] private static ModConfigurationKey<bool> FALLBACK = new ModConfigurationKey<bool>("fallbackToggle", "Use the public proxy servers if the CUSTOM server can't be reached", () => true);
    [AutoRegisterConfigKey] private static ModConfigurationKey<Resolution> RESOLUTION = new ModConfigurationKey<Resolution>("resolutionPreset", "Quality Preset: <color=yellow>⚠</color> QBest will load the best quality it can so be careful when using this setting <color=yellow>⚠</color>", () => Resolution.Q720P);
    [AutoRegisterConfigKey] private static ModConfigurationKey<bool> FORCED = new ModConfigurationKey<bool>("forceCodecToggle", "Force h264 Codec: <color=yellow>⚠</color> Force h264 Codec only works for quality levels Q480P, Q720P, Q1080P <color=yellow>⚠</color>", () => false);

    public override void OnEngineInit()
    {
        config = GetConfiguration();
        config.Save(true);

        Harmony harmony = new Harmony("dev.lecloutpanda.videoproxy");
        harmony.PatchAll();
    }

    [HarmonyPatch(typeof(VideoImportDialog), "OpenRoot")]
    class YouTubeProxy
    {
        [HarmonyPostfix]
        private static void OpenRoot(VideoImportDialog __instance, UIBuilder ui)
        {
            if (config.GetValue(ENABLED))
            {

                UIBuilder uIBuilder = ui;
                LocaleString text = "Nicetube proxy <sup>(Video Proxy Mod)</sup>";
                Button proxyButton1 = uIBuilder.Button(in text);
                proxyButton1.LocalPressed += (IButton button, ButtonEventData eventData) =>
                {
                    proxyButton1.Slot.Parent.GetComponentsInChildren<Button>().ForEach(button => button.Enabled = false);
                    proxyButton1.LabelText = "Importing...";

                    try
                    {
                        TryImport(__instance, proxyButton1);
                    }
                    catch (Exception ex)
                    {
                        proxyButton1.LabelText = $"<alpha=red>Failed to import video. Check logs.";
                        Error(ex);
                    }
                };
            }
        }

        private static void TryImport(VideoImportDialog __instance, Button proxyButton)
        {
            float3 b = float3.Zero;
            float num = __instance.LocalUserRoot?.GlobalScale ?? 1f;

            __instance.Paths.ForEach((item) =>
            {
                Slot slot = __instance.LocalUserSpace.AddSlot("Video Proxy");
                float3 a = __instance.Slot.GlobalPosition;
                slot.GlobalPosition = a + b;
                slot.GlobalRotation = __instance.Slot.GlobalRotation;
                a = float3.One;
                slot.GlobalScale = num * a;
                a = __instance.Slot.Right;
                b += a;
                UniversalImporter.UndoableImport(slot, async () => await CustomImportAsync(__instance.Slot, slot, item, proxyButton));
            });
        }

        private static async Task<Result> CustomImportAsync(Slot __instance, Slot slot, ImportItem item, Button proxyButton)
        {
            try
            {
                Msg($"Attempting to process video URL: {item.filePath}");
                Match match = Regex.Match(item.filePath.ToString(), youtubeIdRegex, RegexOptions.Compiled | RegexOptions.IgnoreCase);

                if (!match.Success) return Fail(proxyButton, "Failed to get video ID from URL");

                string id = match.Groups[3].Value;
                Msg($"Found video id: {id}");

                HttpResponseMessage response = null;
                string content = null;

                foreach (string server in GetServers())
                {
                    try
                    {
                        Uri requestUri = BuildRequestUri(server, id);
                        Msg($"Attempting to fetch URL: {requestUri}");

                        response = await client.GetAsync(requestUri);
                        content = await response.Content.ReadAsStringAsync();
                        break;
                    }
                    catch (Exception ex)
                    {
                        // No usable reply from this server, so move on to the next one if there is one.
                        response = null;
                        Warn($"Unable to connect to proxy server {server}: {ex.Message}");
                    }
                }

                if (response == null) return Fail(proxyButton, "Unable to connect to proxy server");

                if (content.ToLower().StartsWith("error:") || !response.IsSuccessStatusCode)
                    return Fail(proxyButton, $"Failed fetching video URL: ({response.StatusCode}) {content}");

                Uri uri = new Uri(content);
                Msg($"Successfully fetched video URL: {uri}");
                VideoPlayerInterface videoInterface = await slot.SpawnEntity<VideoPlayerInterface, LegacyVideoPlayer>(FavoriteEntity.VideoPlayer);
                videoInterface.InitializeEntity(item.itemName);
                slot = videoInterface.Slot.GetObjectRoot();
                videoInterface.SetSource(uri, true);
                slot.Name = $"Video Proxy: {uri}";

                __instance?.Destroy();
                return Result.Success();
            }
            catch (Exception ex)
            {
                return Fail(proxyButton, ex.Message);
            }
        }

        // Servers to try, in order.
        private static List<string> GetServers()
        {
            List<string> servers = new List<string>();

            switch (config.GetValue(PROXY_LOCATION))
            {
                case ProxyLocation.Australia:
                    servers.Add(AustraliaServer);
                    break;

                case ProxyLocation.NorthAmerica:
                    servers.Add(NorthAmericaServer);
                    break;

                default:
                case ProxyLocation.CUSTOM:
                    servers.Add(config.GetValue(PROXY_URI)?.Trim() ?? "");
                    if (config.GetValue(FALLBACK))
                    {
                        servers.Add(NorthAmericaServer);
                        servers.Add(AustraliaServer);
                    }
                    break;
            }

            return servers;
        }

        private static Uri BuildRequestUri(string server, string id)
        {
            UriBuilder builder = new UriBuilder(server);
            builder.Path = string.Join("/", "reso", GetQuality(), id);
            return builder.Uri;
        }

        private static string GetQuality()
        {
            bool forced = config.GetValue(FORCED);

            switch (config.GetValue(RESOLUTION))
            {
                case Resolution.Q480P: return forced ? "Q480Ph264Forced" : "Q480P";
                case Resolution.Q720P: return forced ? "Q720Ph264Forced" : "Q720P";
                case Resolution.Q1080P: return forced ? "Q1080Ph264Forced" : "Q1080P";
                case Resolution.Q1440P: return "Q1440P";
                case Resolution.Q2160P: return "Q2160P";
                case Resolution.QBest: return "QPoggers";
                default: return "Q720P";
            }
        }

        // Logs the error, shows it on the button and re-enables the dialog so the import can be retried.
        private static Result Fail(Button proxyButton, string error)
        {
            Error(error);

            // The dialog may already be gone, e.g. if another video in the same import succeeded.
            if (proxyButton != null && !proxyButton.IsRemoved)
            {
                proxyButton.LabelText = $"<color=red>{error}</color>";
                proxyButton.Slot.Parent.GetComponentsInChildren<Button>().ForEach(button => button.Enabled = true);
            }

            return Result.Failure(error);
        }
    }
}
