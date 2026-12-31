using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Streamarr.Core.Notifications.Plex
{
    public class PlexSection
    {
        public string Key { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public List<string> Paths { get; set; } = new();
    }

    public interface IPlexServerProxy
    {
        List<PlexSection> GetSections(PlexServerSettings settings);

        // Without a path the whole library is scanned.
        void Refresh(PlexServerSettings settings, string sectionKey, string path = null);
    }

    public class PlexServerProxy : IPlexServerProxy
    {
        private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        public List<PlexSection> GetSections(PlexServerSettings settings)
        {
            using var json = JsonDocument.Parse(Get(settings, "/library/sections"));

            if (!json.RootElement.GetProperty("MediaContainer").TryGetProperty("Directory", out var directories))
            {
                return new List<PlexSection>();
            }

            return directories.EnumerateArray()
                .Select(d => new PlexSection
                {
                    Key = d.GetProperty("key").GetString(),
                    Title = d.GetProperty("title").GetString(),
                    Paths = d.TryGetProperty("Location", out var locations)
                        ? locations.EnumerateArray().Select(l => l.GetProperty("path").GetString()).ToList()
                        : new List<string>()
                })
                .ToList();
        }

        public void Refresh(PlexServerSettings settings, string sectionKey, string path = null)
        {
            var query = path == null ? string.Empty : $"?path={Uri.EscapeDataString(path)}";
            Get(settings, $"/library/sections/{Uri.EscapeDataString(sectionKey)}/refresh{query}");
        }

        private static string Get(PlexServerSettings settings, string pathAndQuery)
        {
            var scheme = settings.UseSsl ? "https" : "http";

            using var request = new HttpRequestMessage(HttpMethod.Get, $"{scheme}://{settings.Host}:{settings.Port}{pathAndQuery}");
            request.Headers.Add("X-Plex-Token", settings.AuthToken);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = _http.Send(request);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new HttpRequestException("Plex rejected the auth token. Sign in with Plex.tv again.");
            }

            response.EnsureSuccessStatusCode();

            return response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        }
    }
}
