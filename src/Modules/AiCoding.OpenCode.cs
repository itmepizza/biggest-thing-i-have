using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

namespace Sill
{
    public partial class AiCodingTool
    {
        // OpenCode keeps assistant usage in a live SQLite (WAL) database. Read it through the
        // SQLite DLL that ships with Windows: no extra assemblies, read-only, never writes.
        const int OpenCodeSqliteOpenReadOnly = 1;
        const int OpenCodeSqliteRow = 100;
        const int OpenCodeSqliteDone = 101;
        const int OpenCodeBusyTimeoutMs = 3000;
        const string OpenCodeSql =
            "SELECT id, session_id, time_created, data FROM session_message " +
            "WHERE type='assistant' AND time_created >= ? AND json_type(data, '$.tokens') IS NOT NULL";

        static readonly JavaScriptSerializer OpenCodeJson = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
        static extern int OpenCodeSqliteOpenV2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_close_v2", CallingConvention = CallingConvention.Cdecl)]
        static extern int OpenCodeSqliteCloseV2(IntPtr db);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_busy_timeout", CallingConvention = CallingConvention.Cdecl)]
        static extern int OpenCodeSqliteBusyTimeout(IntPtr db, int ms);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl)]
        static extern int OpenCodeSqlitePrepareV2(IntPtr db, byte[] sql, int nByte, out IntPtr stmt, IntPtr tail);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_bind_int64", CallingConvention = CallingConvention.Cdecl)]
        static extern int OpenCodeSqliteBindInt64(IntPtr stmt, int index, long value);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)]
        static extern int OpenCodeSqliteStep(IntPtr stmt);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)]
        static extern int OpenCodeSqliteFinalize(IntPtr stmt);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_int64", CallingConvention = CallingConvention.Cdecl)]
        static extern long OpenCodeSqliteColumnInt64(IntPtr stmt, int col);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr OpenCodeSqliteColumnText(IntPtr stmt, int col);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_bytes", CallingConvention = CallingConvention.Cdecl)]
        static extern int OpenCodeSqliteColumnBytes(IntPtr stmt, int col);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_errmsg", CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr OpenCodeSqliteErrMsg(IntPtr db);

        static string OpenCodeDbPath()
        {
            string xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (!string.IsNullOrEmpty(xdg))
                return Path.Combine(Path.Combine(xdg, "opencode"), "opencode.db");
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(Path.Combine(Path.Combine(Path.Combine(home, ".local"), "share"), "opencode"), "opencode.db");
        }

        static byte[] OpenCodeUtf8z(string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s ?? "");
            byte[] z = new byte[b.Length + 1];
            Buffer.BlockCopy(b, 0, z, 0, b.Length);
            return z;
        }

        static string OpenCodePtrText(IntPtr p)
        {
            if (p == IntPtr.Zero) return "";
            int n = 0;
            while (Marshal.ReadByte(p, n) != 0) n++;
            if (n <= 0) return "";
            byte[] b = new byte[n];
            Marshal.Copy(p, b, 0, n);
            return Encoding.UTF8.GetString(b);
        }

        static string OpenCodeErr(IntPtr db)
        {
            if (db == IntPtr.Zero) return "";
            try { return OpenCodePtrText(OpenCodeSqliteErrMsg(db)); }
            catch { return ""; }
        }

        static string OpenCodeColText(IntPtr stmt, int col)
        {
            IntPtr p = OpenCodeSqliteColumnText(stmt, col);
            int n = OpenCodeSqliteColumnBytes(stmt, col);
            if (p == IntPtr.Zero || n <= 0) return "";
            byte[] b = new byte[n];
            Marshal.Copy(p, b, 0, n);
            return Encoding.UTF8.GetString(b);
        }

        static object OpenCodeGet(Dictionary<string, object> d, string k)
        {
            object v;
            return d != null && d.TryGetValue(k, out v) ? v : null;
        }

        static Dictionary<string, object> OpenCodeDict(Dictionary<string, object> d, string k)
        {
            return OpenCodeGet(d, k) as Dictionary<string, object>;
        }

        static string OpenCodeStr(Dictionary<string, object> d, string k)
        {
            return OpenCodeGet(d, k) as string;
        }

        static long OpenCodeLong(Dictionary<string, object> d, string k)
        {
            object v = OpenCodeGet(d, k);
            if (v == null) return 0;
            try { return Convert.ToInt64(v, CultureInfo.InvariantCulture); }
            catch { return 0; }
        }

        partial void ScanOpenCode(int cutoffDay, List<Agg> aggs, List<SessRef> sess, ref bool exists)
        {
            IntPtr db = IntPtr.Zero;
            IntPtr stmt = IntPtr.Zero;
            try
            {
                string file = OpenCodeDbPath();
                if (string.IsNullOrEmpty(file) || !File.Exists(file)) return;
                exists = true;

                int cy = cutoffDay / 10000, cm = (cutoffDay / 100) % 100, cd = cutoffDay % 100;
                DateTime localMidnight = new DateTime(cy, cm, cd, 0, 0, 0, DateTimeKind.Local);
                long cutoffUtcMs = (localMidnight.ToUniversalTime().Ticks - 621355968000000000L) / 10000L;

                int rc = OpenCodeSqliteOpenV2(OpenCodeUtf8z(file), out db, OpenCodeSqliteOpenReadOnly, IntPtr.Zero);
                if (rc != 0)
                {
                    Store.Log(new Exception("OpenCode: sqlite3_open_v2 rc=" + rc + " " + OpenCodeErr(db)));
                    return;
                }
                rc = OpenCodeSqliteBusyTimeout(db, OpenCodeBusyTimeoutMs);
                if (rc != 0)
                    Store.Log(new Exception("OpenCode: sqlite3_busy_timeout rc=" + rc + " " + OpenCodeErr(db)));

                rc = OpenCodeSqlitePrepareV2(db, OpenCodeUtf8z(OpenCodeSql), -1, out stmt, IntPtr.Zero);
                if (rc != 0)
                {
                    Store.Log(new Exception("OpenCode: sqlite3_prepare_v2 rc=" + rc + " " + OpenCodeErr(db)));
                    return;
                }
                rc = OpenCodeSqliteBindInt64(stmt, 1, cutoffUtcMs);
                if (rc != 0)
                {
                    Store.Log(new Exception("OpenCode: sqlite3_bind_int64 rc=" + rc + " " + OpenCodeErr(db)));
                    return;
                }

                // Merge into any OpenCode rows already present, otherwise append new entries.
                var byKey = new Dictionary<string, Agg>();
                for (int i = 0; i < aggs.Count; i++)
                {
                    Agg a = aggs[i];
                    if (a == null || a.Source != "OpenCode") continue;
                    string k = a.Day + "|" + a.Hour + "|OpenCode|" + (a.Model ?? "");
                    if (!byKey.ContainsKey(k)) byKey[k] = a;
                }
                var seenSess = new HashSet<string>();
                for (int i = 0; i < sess.Count; i++)
                {
                    SessRef sr = sess[i];
                    if (sr == null || sr.Id == null || !sr.Id.StartsWith("OpenCode|", StringComparison.Ordinal)) continue;
                    seenSess.Add(sr.Day + "|" + sr.Id);
                }

                while (true)
                {
                    rc = OpenCodeSqliteStep(stmt);
                    if (rc == OpenCodeSqliteDone) break;
                    if (rc != OpenCodeSqliteRow)
                    {
                        Store.Log(new Exception("OpenCode: sqlite3_step rc=" + rc + " " + OpenCodeErr(db)));
                        break;
                    }
                    try
                    {
                        string sid = OpenCodeColText(stmt, 1);
                        long ms = OpenCodeSqliteColumnInt64(stmt, 2);
                        string data = OpenCodeColText(stmt, 3);
                        if (string.IsNullOrEmpty(data)) continue;

                        var o = OpenCodeJson.DeserializeObject(data) as Dictionary<string, object>;
                        if (o == null) continue;
                        var tk = OpenCodeDict(o, "tokens");
                        if (tk == null) continue;

                        long inTok = OpenCodeLong(tk, "input");
                        long outTok = OpenCodeLong(tk, "output") + OpenCodeLong(tk, "reasoning");
                        var cache = OpenCodeDict(tk, "cache");
                        long cc = cache == null ? 0 : OpenCodeLong(cache, "write");
                        long cr = cache == null ? 0 : OpenCodeLong(cache, "read");
                        if (inTok + outTok + cc + cr <= 0) continue;

                        DateTime dt = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(ms).ToLocalTime();
                        int day = dt.Year * 10000 + dt.Month * 100 + dt.Day;
                        if (day < cutoffDay) continue;

                        string model = "";
                        var md = OpenCodeDict(o, "model");
                        if (md != null)
                        {
                            model = OpenCodeStr(md, "id");
                            if (string.IsNullOrEmpty(model)) model = OpenCodeStr(md, "providerID");
                        }
                        if (string.IsNullOrEmpty(model)) model = "opencode";
                        model = string.Intern(model);

                        double cost = 0;
                        object cv = OpenCodeGet(o, "cost");
                        if (cv is int || cv is long || cv is double || cv is decimal || cv is float)
                            cost = Convert.ToDouble(cv, CultureInfo.InvariantCulture);

                        int hour = dt.Hour;
                        string key = day + "|" + hour + "|OpenCode|" + model;
                        Agg a;
                        if (!byKey.TryGetValue(key, out a))
                        {
                            a = new Agg { Day = day, Hour = hour, Source = "OpenCode", Model = model };
                            byKey[key] = a;
                            aggs.Add(a);
                        }
                        a.In += inTok; a.Out += outTok; a.Cc += cc; a.Cr += cr; a.Cost += cost; a.Msgs++;

                        if (sid.Length > 0)
                        {
                            string sidKey = day + "|OpenCode|" + sid;
                            if (seenSess.Add(sidKey))
                                sess.Add(new SessRef { Day = day, Id = "OpenCode|" + sid });
                        }
                    }
                    catch { }
                }
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            catch (BadImageFormatException) { }
            catch (Exception e) { Store.Log(e); }
            finally
            {
                if (stmt != IntPtr.Zero) { try { OpenCodeSqliteFinalize(stmt); } catch { } }
                if (db != IntPtr.Zero) { try { OpenCodeSqliteCloseV2(db); } catch { } }
            }
        }
    }
}
