using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Sill
{
    public static class Store
    {
        public static readonly string Dir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sill");
        static readonly JavaScriptSerializer js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        static Store() { Directory.CreateDirectory(Dir); }

        public static string PathOf(string name) { return Path.Combine(Dir, name + ".json"); }
        public static string Json(object o) { return js.Serialize(o); }
        public static T Parse<T>(string json) { return js.Deserialize<T>(json); }

        public static T Load<T>(string name) where T : class, new()
        {
            try
            {
                var p = PathOf(name);
                if (File.Exists(p)) return js.Deserialize<T>(File.ReadAllText(p)) ?? new T();
            }
            catch (Exception e) { Log(e); }
            return new T();
        }

        public static void Save(string name, object o)
        {
            try
            {
                // write to a temp file first so a crash mid-write cannot corrupt the user's data
                var p = PathOf(name); var tmp = p + ".tmp";
                File.WriteAllText(tmp, js.Serialize(o));
                if (File.Exists(p)) File.Replace(tmp, p, null); else File.Move(tmp, p);
            }
            catch (Exception e) { Log(e); }
        }

        public static void Log(Exception e)
        {
            try { File.AppendAllText(Path.Combine(Dir, "error.log"), DateTime.Now + " " + e + "\r\n\r\n"); } catch { }
        }
    }

    public static class Net
    {
        static readonly HttpClient http = Make();
        static HttpClient Make()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var c = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Sill/1.0");
            return c;
        }
        // Throws on network failure: callers show their own "offline" state.
        public static Task<string> Get(string url) { return http.GetStringAsync(url); }
    }
}
