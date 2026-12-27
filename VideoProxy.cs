using FrooxEngine.UIX;
using FrooxEngine;
using FrooxEngine.Store;
using HarmonyLib;
using ResoniteModLoader;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Elements.Core;
using SkyFrost.Base;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Collections.Generic;

public class VideoProxy : ResoniteMod
{
    public const string VersionString = "1.6.1";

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

    private static readonly TimeSpan LookupTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan AudioDownloadTimeout = TimeSpan.FromMinutes(10);

    public static ModConfiguration config;
    [AutoRegisterConfigKey] private static ModConfigurationKey<bool> ENABLED = new ModConfigurationKey<bool>("enabledToggle", "Generate option to use VideoProxy when importing a video", () => true);
    [AutoRegisterConfigKey] private static ModConfigurationKey<ProxyLocation> PROXY_LOCATION = new ModConfigurationKey<ProxyLocation>("serverRegion", "Proxy Server Region", () => ProxyLocation.NorthAmerica);
    [AutoRegisterConfigKey] private static ModConfigurationKey<string> PROXY_URI = new ModConfigurationKey<string>("serverAddress", "Proxy Server address(Used when the Proxy or Fallback Server Region is set to CUSTOM)", () => "http://127.0.0.1:8080/");
    [AutoRegisterConfigKey] private static ModConfigurationKey<bool> FALLBACK = new ModConfigurationKey<bool>("fallbackToggle", "Use the fallback server if the proxy server can't be reached or fails", () => true);
    [AutoRegisterConfigKey] private static ModConfigurationKey<ProxyLocation> FALLBACK_LOCATION = new ModConfigurationKey<ProxyLocation>("fallbackRegion", "Fallback Server Region", () => ProxyLocation.Australia);
    [AutoRegisterConfigKey] private static ModConfigurationKey<int> FALLBACK_DELAY = new ModConfigurationKey<int>("fallbackDelay", "Fallback delay: seconds to wait for a server to respond before giving up on it (1-600)", () => 30, valueValidator: seconds => seconds >= 1 && seconds <= 600);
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
                AddImportButton(__instance, ui, "Nicetube proxy <sup>(Video Proxy Mod)</sup>", audio: false);
                AddImportButton(__instance, ui, "Nicetube audio <sup>(Video Proxy Mod)</sup>", audio: true);
            }
        }

        private static void AddImportButton(VideoImportDialog __instance, UIBuilder ui, LocaleString text, bool audio)
        {
            Button proxyButton = ui.Button(in text);
            proxyButton.LocalPressed += (IButton button, ButtonEventData eventData) =>
            {
                proxyButton.Slot.Parent.GetComponentsInChildren<Button>().ForEach(button => button.Enabled = false);
                proxyButton.LabelText = "Importing...";

                try
                {
                    TryImport(__instance, proxyButton, audio);
                }
                catch (Exception ex)
                {
                    proxyButton.LabelText = $"<color=red>Failed to import. Check logs.";
                    Error(ex);
                }
            };
        }

        private static void TryImport(VideoImportDialog __instance, Button proxyButton, bool audio)
        {
            float3 b = float3.Zero;
            float num = __instance.LocalUserRoot?.GlobalScale ?? 1f;

            Slot dialog = __instance.Slot;
            CancellationTokenSource cancel = new CancellationTokenSource();
            Action<IDestroyable> onDialogDestroyed = _ => cancel.Cancel();
            dialog.Destroyed += onDialogDestroyed;
            Action closeDialog = () =>
            {
                dialog.Destroyed -= onDialogDestroyed;
                dialog.Destroy();
            };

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
                UniversalImporter.UndoableImport(slot, async () => await CustomImportAsync(closeDialog, slot, item, proxyButton, audio, cancel.Token));
            });
        }

        private static async Task<Result> CustomImportAsync(Action closeDialog, Slot slot, ImportItem item, Button proxyButton, bool audio, CancellationToken cancel)
        {
            try
            {
                Msg($"Attempting to process video URL: {item.filePath}");
                Match match = Regex.Match(item.filePath.ToString(), youtubeIdRegex, RegexOptions.Compiled | RegexOptions.IgnoreCase);

                if (!match.Success) return Fail(proxyButton, "Failed to get video ID from URL");

                string id = match.Groups[3].Value;
                Msg($"Found video id: {id}");

                Uri uri = null;
                Uri localUri = null;
                string error = null;

                TimeSpan connectTimeout = TimeSpan.FromSeconds(config.GetValue(FALLBACK_DELAY));

                using HttpClient client = new HttpClient(new SocketsHttpHandler { ConnectTimeout = connectTimeout, ConnectCallback = (context, timeout) => ConnectWithRetry(context, timeout, cancel) })
                {
                    Timeout = Timeout.InfiniteTimeSpan
                };

                List<ProxyLocation> locations = GetLocations();
                foreach (ProxyLocation location in locations)
                {
                    string server = GetServer(location);
                    if (location != locations[0] && proxyButton != null && !proxyButton.IsRemoved)
                        proxyButton.LabelText = $"<color=red>Falling back to {GetDisplayName(location)} server</color>\n<color=white>Importing...</color>";

                    try
                    {
                        await CheckServer(client, server, connectTimeout, cancel);

                        Uri requestUri = BuildRequestUri(server, audio ? "oggvorbis" : GetQuality(), id);
                        Msg($"Attempting to fetch URL: {requestUri}");

                        Uri result = await FetchUri(client, server, requestUri, audio, connectTimeout, cancel);
                        Msg($"Successfully fetched video URL: {result}");

                        if (audio) localUri = await DownloadAudio(client, result, slot.Engine.LocalDB, cancel);
                        uri = result;
                        break;
                    }
                    catch (Exception ex) when (!cancel.IsCancellationRequested)
                    {
                        error = ex.Message;
                        Warn($"Proxy server {server} failed: {error}");
                    }
                }

                if (uri == null) return Fail(proxyButton, error);

                cancel.ThrowIfCancellationRequested();
                if (audio) await SpawnAudio(slot, uri, localUri);
                else await SpawnVideo(slot, uri, item.itemName);

                closeDialog();
                return Result.Success();
            }
            catch (Exception) when (cancel.IsCancellationRequested)
            {
                Msg($"Import cancelled: {item.filePath}");
                slot.Destroy();
                return Result.Failure("Import cancelled");
            }
            catch (Exception ex)
            {
                return Fail(proxyButton, ex.Message);
            }
        }

        private static async Task SpawnVideo(Slot slot, Uri uri, string name)
        {
            VideoPlayerInterface videoInterface = await slot.SpawnEntity<VideoPlayerInterface, LegacyVideoPlayer>(FavoriteEntity.VideoPlayer);
            videoInterface.InitializeEntity(name);
            videoInterface.SetSource(uri, true);
            videoInterface.Slot.GetObjectRoot().Name = $"Video Proxy: {uri}";
        }

        private static async Task SpawnAudio(Slot slot, Uri uri, Uri localUri)
        {
            string name = Path.GetFileName(uri.LocalPath);
            AudioPlayerInterface audioInterface = await slot.SpawnEntity<AudioPlayerInterface, LegacyAudioPlayer>(FavoriteEntity.AudioPlayer);
            audioInterface.InitializeEntity(name);
            audioInterface.SetSource(localUri);
            audioInterface.SetType(AudioTypeGroup.Multimedia, spatialize: true, doppler: 1f);
            audioInterface.Slot.GetObjectRoot().Name = $"Video Proxy: {name}";
        }

        private static async Task<Uri> DownloadAudio(HttpClient client, Uri uri, LocalDB localDB, CancellationToken cancel)
        {
            string path = localDB.GetTempFilePath("ogg");
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(AudioDownloadTimeout);
            try
            {
                using (System.IO.Stream download = await client.GetStreamAsync(uri, timeout.Token))
                using (FileStream file = File.Create(path))
                    await download.CopyToAsync(file, timeout.Token);

                return await localDB.ImportLocalAssetAsync(path, LocalDB.ImportLocation.Move);
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                throw new TimeoutException("Timed out downloading audio");
            }
            finally
            {
                File.Delete(path);
            }
        }

        private static async ValueTask<System.IO.Stream> ConnectWithRetry(SocketsHttpConnectionContext context, CancellationToken connectTimeout, CancellationToken cancel)
        {
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(connectTimeout, cancel);
            while (true)
            {
                Socket socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(context.DnsEndPoint, stop.Token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (Exception ex)
                {
                    socket.Dispose();
                    if (ex is not SocketException) throw;
                }

                await Task.Delay(TimeSpan.FromSeconds(1), stop.Token);
            }
        }

        private static async Task CheckServer(HttpClient client, string server, TimeSpan timeout, CancellationToken cancel)
        {
            using CancellationTokenSource checkTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            checkTimeout.CancelAfter(timeout);
            try
            {
                using HttpResponseMessage response = await client.GetAsync(new UriBuilder(server).Uri, HttpCompletionOption.ResponseHeadersRead, checkTimeout.Token);
            }
            catch (Exception ex) when (!cancel.IsCancellationRequested)
            {
                throw new HttpRequestException("Proxy server isn't responding", ex);
            }
        }

        private static async Task WatchServer(HttpClient client, string server, TimeSpan timeout, CancellationToken cancel)
        {
            while (true)
            {
                await Task.Delay(CheckInterval, cancel);
                await CheckServer(client, server, timeout, cancel);
            }
        }

        private static async Task<Uri> FetchUri(HttpClient client, string server, Uri requestUri, bool audio, TimeSpan checkTimeout, CancellationToken cancel)
        {
            using CancellationTokenSource requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            requestTimeout.CancelAfter(LookupTimeout);
            try
            {
                Task<HttpResponseMessage> request = client.GetAsync(requestUri, requestTimeout.Token);
                await await Task.WhenAny(request, WatchServer(client, server, checkTimeout, requestTimeout.Token));

                using HttpResponseMessage response = await request;
                string content = await response.Content.ReadAsStringAsync();

                if (content.StartsWith("error:", StringComparison.OrdinalIgnoreCase) || !response.IsSuccessStatusCode)
                    throw new HttpRequestException($"Failed fetching video URL: ({response.StatusCode}) {content}");

                if (!Uri.TryCreate(content, UriKind.Absolute, out Uri uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                    throw new HttpRequestException("Proxy server sent an invalid reply");

                if (audio && !uri.LocalPath.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase))
                    throw new HttpRequestException("Proxy server doesn't support audio");

                return uri;
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                throw new TimeoutException(requestTimeout.IsCancellationRequested ? "Proxy server took too long to respond" : "Unable to connect to proxy server");
            }
            catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConnectionError && !cancel.IsCancellationRequested)
            {
                throw new HttpRequestException("Unable to connect to proxy server", ex);
            }
            finally
            {
                requestTimeout.Cancel();
            }
        }

        private static List<ProxyLocation> GetLocations()
        {
            ProxyLocation primary = config.GetValue(PROXY_LOCATION);
            ProxyLocation fallback = config.GetValue(FALLBACK_LOCATION);

            List<ProxyLocation> locations = new List<ProxyLocation> { primary };
            if (config.GetValue(FALLBACK) && fallback != primary) locations.Add(fallback);
            return locations;
        }

        private static string GetDisplayName(ProxyLocation location)
        {
            switch (location)
            {
                case ProxyLocation.NorthAmerica: return "North America";
                case ProxyLocation.CUSTOM: return "custom";
                default: return location.ToString();
            }
        }

        private static string GetServer(ProxyLocation location)
        {
            switch (location)
            {
                case ProxyLocation.Australia: return AustraliaServer;
                case ProxyLocation.NorthAmerica: return NorthAmericaServer;
                default: return config.GetValue(PROXY_URI)?.Trim() ?? "";
            }
        }

        private static Uri BuildRequestUri(string server, string format, string id)
        {
            UriBuilder builder = new UriBuilder(server);
            builder.Path = string.Join("/", "reso", format, id);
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

        private static Result Fail(Button proxyButton, string error)
        {
            Error(error);

            if (proxyButton != null && !proxyButton.IsRemoved)
            {
                proxyButton.LabelText = $"<color=red>{error}</color>";
                proxyButton.Slot.Parent.GetComponentsInChildren<Button>().ForEach(button => button.Enabled = true);
            }

            return Result.Failure(error);
        }
    }
}
