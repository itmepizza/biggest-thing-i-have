using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Sill
{
    // Google sign-in for a desktop app: OAuth 2.0 authorization code + PKCE over a loopback redirect.
    // The client ID is public by design for installed apps. Each user signs in with their own Google account;
    // the refresh token is encrypted with DPAPI (CurrentUser), so it only opens on this Windows account.
    public static class GoogleAuth
    {
        // Set from Google Cloud Console (OAuth client, type "Desktop app"). The packager refuses the placeholder.
        public const string ClientId = "PUT_CLIENT_ID_HERE.apps.googleusercontent.com";
        public const string ClientSecret = "";      // Desktop clients may have one; leave empty if Google shows none.
        const string Scope = "https://www.googleapis.com/auth/calendar.readonly";

        static readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        static readonly JavaScriptSerializer js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        static readonly string TokenFile = Path.Combine(Store.Dir, "google.bin");
        static string accessToken; static DateTime accessExpiry = DateTime.MinValue;

        public static bool Configured { get { return !ClientId.StartsWith("PUT_CLIENT_ID"); } }
        public static bool SignedIn { get { return File.Exists(TokenFile); } }

        public static void SignOut()
        {
            try { if (File.Exists(TokenFile)) File.Delete(TokenFile); } catch (Exception e) { Store.Log(e); }
            accessToken = null; accessExpiry = DateTime.MinValue;
        }

        // Blocks while the browser is open: call from a background thread only.
        public static void SignIn()
        {
            if (!Configured) throw new InvalidOperationException("Chưa cấu hình Google Client ID trong bản build này.");

            var verifier = Rand(64);
            var challenge = Base64Url(SHA256.Create().ComputeHash(Encoding.ASCII.GetBytes(verifier)));
            var state = Rand(24);

            int port = FreePort();
            var redirect = "http://127.0.0.1:" + port + "/";
            var listener = new HttpListener();
            listener.Prefixes.Add(redirect);
            listener.Start();
            try
            {
                var url = "https://accounts.google.com/o/oauth2/v2/auth?" + Query(new[]
                {
                    "client_id", ClientId, "redirect_uri", redirect, "response_type", "code", "scope", Scope,
                    "access_type", "offline", "prompt", "consent", "state", state,
                    "code_challenge", challenge, "code_challenge_method", "S256"
                });
                Process.Start(url);

                var ctx = WaitFor(listener, TimeSpan.FromMinutes(3));
                var q = ctx.Request.QueryString;
                string html = q["error"] != null
                    ? "<h3>Không đăng nhập được.</h3><p>Bạn có thể đóng tab này và thử lại trong Sill.</p>"
                    : "<h3>Đã đăng nhập Sill.</h3><p>Bạn có thể đóng tab này.</p>";
                var bytes = Encoding.UTF8.GetBytes("<!doctype html><meta charset='utf-8'><body style='font-family:Segoe UI;background:#0B0F10;color:#E8F1F0;padding:32px'>" + html + "</body>");
                ctx.Response.ContentType = "text/html; charset=utf-8";
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                ctx.Response.Close();

                if (q["error"] != null) throw new InvalidOperationException("Google từ chối: " + q["error"]);
                if (q["state"] != state) throw new InvalidOperationException("Phản hồi đăng nhập không khớp, thử lại.");
                var code = q["code"];

                var form = new Dictionary<string, string>
                {
                    { "client_id", ClientId }, { "code", code }, { "code_verifier", verifier },
                    { "grant_type", "authorization_code" }, { "redirect_uri", redirect }
                };
                if (ClientSecret.Length > 0) form["client_secret"] = ClientSecret;
                var tok = Token(form);
                if (!tok.ContainsKey("refresh_token")) throw new InvalidOperationException("Google không cấp refresh token.");
                Save((string)tok["refresh_token"]);
                Remember(tok);
            }
            finally { listener.Stop(); listener.Close(); }
        }

        // Returns a valid access token, refreshing it when needed. Throws when signed out or offline.
        public static async Task<string> AccessTokenAsync()
        {
            if (accessToken != null && DateTime.UtcNow < accessExpiry.AddMinutes(-2)) return accessToken;
            if (!SignedIn) throw new InvalidOperationException("Chưa đăng nhập Google.");
            var form = new Dictionary<string, string>
            {
                { "client_id", ClientId }, { "grant_type", "refresh_token" }, { "refresh_token", Load() }
            };
            if (ClientSecret.Length > 0) form["client_secret"] = ClientSecret;
            var tok = await TokenAsync(form);
            if (tok.ContainsKey("refresh_token")) Save((string)tok["refresh_token"]);   // Google may rotate it
            Remember(tok);
            return accessToken;
        }

        // Reads the primary calendar for the next 30 days. Returns (googleId, title, startLocal, allDay).
        public static async Task<List<Tuple<string, string, DateTime, bool>>> UpcomingAsync(int days = 30)
        {
            var token = await AccessTokenAsync();
            var from = DateTime.UtcNow.Date; var to = from.AddDays(days);
            var url = "https://www.googleapis.com/calendar/v3/calendars/primary/events?" + Query(new[]
            {
                "singleEvents", "true", "orderBy", "startTime", "maxResults", "250",
                "timeMin", from.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), "timeMax", to.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'")
            });
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            var resp = await http.SendAsync(req);
            var body = await resp.Content.ReadAsStringAsync();
            if (resp.StatusCode == HttpStatusCode.Unauthorized) { accessToken = null; throw new InvalidOperationException("Phiên Google hết hạn, đăng nhập lại."); }
            if (!resp.IsSuccessStatusCode) throw new InvalidOperationException("Google Calendar lỗi " + (int)resp.StatusCode);

            var root = js.Deserialize<Dictionary<string, object>>(body);
            var result = new List<Tuple<string, string, DateTime, bool>>();
            object items;
            if (root == null || !root.TryGetValue("items", out items) || items == null) return result;
            foreach (Dictionary<string, object> it in (object[])items)
            {
                var start = it.ContainsKey("start") ? (Dictionary<string, object>)it["start"] : null;
                if (start == null || !it.ContainsKey("id")) continue;
                var id = (string)it["id"];
                var title = it.ContainsKey("summary") ? (string)it["summary"] : "(không tiêu đề)";
                if (start.ContainsKey("dateTime"))
                {
                    var t = DateTimeOffset.Parse((string)start["dateTime"], System.Globalization.CultureInfo.InvariantCulture).LocalDateTime;
                    result.Add(Tuple.Create(id, title, t, false));
                }
                else if (start.ContainsKey("date"))
                {
                    var d = DateTime.ParseExact((string)start["date"], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                    result.Add(Tuple.Create(id, title, d, true));
                }
            }
            return result;
        }

        // ---- token helpers ----
        static Dictionary<string, object> Token(Dictionary<string, string> form) { return TokenAsync(form).GetAwaiter().GetResult(); }

        static async Task<Dictionary<string, object>> TokenAsync(Dictionary<string, string> form)
        {
            var resp = await http.PostAsync("https://oauth2.googleapis.com/token", new FormUrlEncodedContent(form));
            var body = await resp.Content.ReadAsStringAsync();
            var d = js.Deserialize<Dictionary<string, object>>(body) ?? new Dictionary<string, object>();
            if (!resp.IsSuccessStatusCode) throw new InvalidOperationException("Đổi token thất bại: " + (d.ContainsKey("error") ? d["error"] : resp.StatusCode.ToString()));
            return d;
        }

        static void Remember(Dictionary<string, object> tok)
        {
            accessToken = (string)tok["access_token"];
            accessExpiry = DateTime.UtcNow.AddSeconds(Convert.ToDouble(tok["expires_in"]));
        }

        static void Save(string refresh)
        {
            var enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(refresh), null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(TokenFile, enc);
        }

        static string Load()
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(TokenFile), null, DataProtectionScope.CurrentUser));
        }

        static HttpListenerContext WaitFor(HttpListener l, TimeSpan timeout)
        {
            var task = l.GetContextAsync();
            if (!task.Wait(timeout)) throw new TimeoutException("Hết thời gian chờ đăng nhập.");
            return task.Result;
        }

        static int FreePort()
        {
            var t = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            t.Start(); var p = ((IPEndPoint)t.LocalEndpoint).Port; t.Stop(); return p;
        }

        static string Rand(int n)
        {
            const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~";
            var buf = new byte[n]; using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(buf);
            var sb = new StringBuilder(n);
            foreach (var b in buf) sb.Append(chars[b % chars.Length]);
            return sb.ToString();
        }

        static string Base64Url(byte[] b) { return Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_'); }

        static string Query(string[] kv)
        {
            var parts = new List<string>();
            for (int i = 0; i < kv.Length; i += 2) parts.Add(Uri.EscapeDataString(kv[i]) + "=" + Uri.EscapeDataString(kv[i + 1]));
            return string.Join("&", parts);
        }
    }
}
