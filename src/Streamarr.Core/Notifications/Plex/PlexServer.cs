using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentValidation.Results;
using NLog;
using Streamarr.Common.Disk;
using Streamarr.Core.Configuration;

namespace Streamarr.Core.Notifications.Plex
{
    public class PlexServer : NotificationBase<PlexServerSettings>
    {
        private static readonly HttpClient _http = new HttpClient();

        private static readonly JsonSerializerOptions _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly IPlexServerProxy _proxy;
        private readonly IConfigService _configService;
        private readonly Logger _logger;

        public PlexServer(IPlexServerProxy proxy, IConfigService configService, Logger logger)
        {
            _proxy = proxy;
            _configService = configService;
            _logger = logger;
        }

        public override string Name => "Plex Media Server";

        // Plex has no use for the events of a live stream that is still being recorded.
        public override bool SupportsOnGrab => false;
        public override bool SupportsOnLiveStreamStart => false;
        public override bool SupportsOnLiveStreamEnd => false;
        public override bool SupportsOnChannelAdded => false;

        public override void OnDownload(ContentDownloadedMessage message) => ScanFolder(message.FolderPath);

        public override void OnFilesChanged(string folderPath) => ScanFolder(folderPath);

        public override object RequestAction(string action, IDictionary<string, string> query)
        {
            if (action == "startOAuth")
            {
                return StartOAuth();
            }

            if (action == "getOAuthToken")
            {
                query.TryGetValue("pinId", out var pinId);
                return GetOAuthToken(pinId);
            }

            return null;
        }

        public override ValidationResult Test()
        {
            var failures = new List<ValidationFailure>();

            try
            {
                var sections = _proxy.GetSections(Settings);
                _logger.Info("Connected to Plex. Libraries: {0}", string.Join("; ", sections.Select(Describe)));
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Unable to connect to Plex server");
                failures.Add(new ValidationFailure("Host", $"Unable to connect to Plex server: {ex.Message}"));
            }

            return new ValidationResult(failures);
        }

        private object StartOAuth()
        {
            var clientId = _configService.PlexClientIdentifier;

            var request = new HttpRequestMessage(HttpMethod.Post, "https://plex.tv/api/v2/pins");
            AddPlexHeaders(request, clientId);
            request.Content = new StringContent("{\"strong\":true}", Encoding.UTF8, "application/json");

            var response = _http.SendAsync(request).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();

            var json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var pin = JsonSerializer.Deserialize<PlexPin>(json, _jsonOptions);

            var oAuthUrl = $"https://app.plex.tv/auth#?" +
                           $"clientID={Uri.EscapeDataString(clientId)}" +
                           $"&code={pin.Code}" +
                           $"&context%5Bdevice%5D%5Bproduct%5D=Streamarr";

            _logger.Debug("Plex OAuth PIN {0} created (code: {1})", pin.Id, pin.Code);

            return new { OAuthUrl = oAuthUrl, PinId = pin.Id };
        }

        private object GetOAuthToken(string pinId)
        {
            if (string.IsNullOrWhiteSpace(pinId))
            {
                return new { AuthToken = (string)null };
            }

            var clientId = _configService.PlexClientIdentifier;

            var request = new HttpRequestMessage(HttpMethod.Get, $"https://plex.tv/api/v2/pins/{pinId}");
            AddPlexHeaders(request, clientId);

            var response = _http.SendAsync(request).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();

            var json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var pin = JsonSerializer.Deserialize<PlexPin>(json, _jsonOptions);

            return new { AuthToken = pin.AuthToken };
        }

        private void ScanFolder(string folderPath)
        {
            var path = ToPlexPath(folderPath);
            var sections = _proxy.GetSections(Settings);
            var matching = sections.Where(s => s.Paths.Any(p => IsSameOrInside(path, p))).ToList();

            foreach (var section in matching)
            {
                _logger.Debug("Asking Plex to scan '{0}' in library '{1}'", path, section.Title);
                _proxy.Refresh(Settings, section.Key, path.FullPath);
            }

            if (matching.Any())
            {
                return;
            }

            _logger.Warn(
                "No Plex library contains '{0}', so all of them are scanned. If Plex sees this folder under another path, set the path mapping of the connection. Plex libraries: {1}",
                path,
                string.Join("; ", sections.Select(Describe)));

            foreach (var section in sections)
            {
                _proxy.Refresh(Settings, section.Key);
            }
        }

        private OsPath ToPlexPath(string folderPath)
        {
            var path = new OsPath(folderPath);

            if (string.IsNullOrWhiteSpace(Settings.MapFrom) || string.IsNullOrWhiteSpace(Settings.MapTo))
            {
                return path;
            }

            var from = new OsPath(Settings.MapFrom);

            return IsSameOrInside(path, Settings.MapFrom) ? new OsPath(Settings.MapTo) + (path - from) : path;
        }

        private static bool IsSameOrInside(OsPath path, string parent)
        {
            var parentPath = new OsPath(parent).AsDirectory();

            return parentPath.Contains(path.AsDirectory());
        }

        private static string Describe(PlexSection section) => $"{section.Title} ({string.Join(", ", section.Paths)})";

        private static void AddPlexHeaders(HttpRequestMessage request, string clientId)
        {
            request.Headers.Add("X-Plex-Client-Identifier", clientId);
            request.Headers.Add("X-Plex-Product", "Streamarr");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }

        private class PlexPin
        {
            [JsonPropertyName("id")]
            public long Id { get; set; }

            [JsonPropertyName("code")]
            public string Code { get; set; }

            [JsonPropertyName("authToken")]
            public string AuthToken { get; set; }
        }
    }
}
