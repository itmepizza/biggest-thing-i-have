using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Sill
{
    // Minimal iCalendar (.ics) reader: VEVENT with UID, DTSTART, SUMMARY.
    // Streams the file line by line, so a large file costs little RAM. Repeat rules (RRULE) are not expanded.
    public static class IcsReader
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // Returns (uid, title, start in local time, allDay).
        public static List<Tuple<string, string, DateTime, bool>> Read(string path)
        {
            var result = new List<Tuple<string, string, DateTime, bool>>();
            string uid = null, summary = null, start = null, startTz = null; bool inEvent = false;

            foreach (var line in Lines(path))
            {
                if (line == "BEGIN:VEVENT") { inEvent = true; uid = summary = start = startTz = null; continue; }
                if (line == "END:VEVENT")
                {
                    inEvent = false;
                    DateTime at; bool allDay;
                    if (start != null && TryParse(start, startTz, out at, out allDay))
                        result.Add(Tuple.Create(uid ?? Guid.NewGuid().ToString("N"), summary ?? "(không tiêu đề)", at, allDay));
                    continue;
                }
                if (!inEvent) continue;

                int colon = line.IndexOf(':');
                if (colon < 0) continue;
                var name = line.Substring(0, colon).Split(';')[0].ToUpperInvariant();
                var value = line.Substring(colon + 1);
                if (name == "UID") uid = value;
                else if (name == "SUMMARY") summary = Unescape(value);
                else if (name == "DTSTART") { start = value; startTz = TzidOf(line.Substring(0, colon)); }
            }
            return result;
        }

        // yyyyMMdd = all day (same date everywhere). yyyyMMddTHHmmss[Z] = timed.
        // Z = UTC, converted to this PC's zone. TZID = the event's own zone, converted to this PC's zone.
        // No TZID and no Z = floating time, read as this PC's zone.
        static bool TryParse(string v, string tzid, out DateTime at, out bool allDay)
        {
            allDay = v.IndexOf('T') < 0;
            if (allDay) return DateTime.TryParseExact(v, "yyyyMMdd", Inv, DateTimeStyles.None, out at);

            bool utc = v.EndsWith("Z", StringComparison.Ordinal);
            var core = utc ? v.Substring(0, v.Length - 1) : v;
            if (!DateTime.TryParseExact(core, "yyyyMMdd'T'HHmmss", Inv, DateTimeStyles.None, out at)) return false;
            if (utc) { at = DateTime.SpecifyKind(at, DateTimeKind.Utc).ToLocalTime(); return true; }

            TimeZoneInfo zone;
            if (tzid != null && TryZone(tzid, out zone))
                at = TimeZoneInfo.ConvertTimeToUtc(at, zone).ToLocalTime();
            return true;
        }

        static string TzidOf(string head)
        {
            foreach (var p in head.Split(';'))
                if (p.StartsWith("TZID=", StringComparison.OrdinalIgnoreCase)) return p.Substring(5).Trim('"');
            return null;
        }

        // IANA names used by most .ics files -> Windows zone IDs (.NET Framework 4.8 only knows the Windows ones).
        static readonly Dictionary<string, string> WinIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "Asia/Ho_Chi_Minh", "SE Asia Standard Time" }, { "Asia/Saigon", "SE Asia Standard Time" },
            { "Asia/Hanoi", "SE Asia Standard Time" }, { "Asia/Bangkok", "SE Asia Standard Time" },
            { "Asia/Jakarta", "SE Asia Standard Time" }, { "Asia/Singapore", "Singapore Standard Time" },
            { "Asia/Kuala_Lumpur", "Singapore Standard Time" }, { "Asia/Manila", "Singapore Standard Time" },
            { "Asia/Kolkata", "India Standard Time" }, { "Asia/Shanghai", "China Standard Time" },
            { "Asia/Hong_Kong", "China Standard Time" }, { "Asia/Taipei", "Taipei Standard Time" },
            { "Asia/Tokyo", "Tokyo Standard Time" }, { "Asia/Seoul", "Korea Standard Time" },
            { "Europe/London", "GMT Standard Time" }, { "Europe/Paris", "Romance Standard Time" },
            { "Europe/Madrid", "Romance Standard Time" }, { "Europe/Berlin", "W. Europe Standard Time" },
            { "Europe/Amsterdam", "W. Europe Standard Time" }, { "Europe/Rome", "W. Europe Standard Time" },
            { "Europe/Moscow", "Russian Standard Time" },
            { "America/New_York", "Eastern Standard Time" }, { "America/Toronto", "Eastern Standard Time" },
            { "America/Chicago", "Central Standard Time" }, { "America/Denver", "Mountain Standard Time" },
            { "America/Los_Angeles", "Pacific Standard Time" },
            { "Australia/Sydney", "AUS Eastern Standard Time" }, { "Australia/Melbourne", "AUS Eastern Standard Time" },
            { "Pacific/Auckland", "New Zealand Standard Time" }, { "UTC", "UTC" }, { "Etc/UTC", "UTC" }
        };

        static bool TryZone(string tzid, out TimeZoneInfo zone)
        {
            string win;
            if (!WinIds.TryGetValue(tzid, out win)) win = tzid;   // already a Windows ID?
            try { zone = TimeZoneInfo.FindSystemTimeZoneById(win); return true; }
            catch (Exception) { zone = null; return false; }   // unknown zone: fall back to this PC's zone
        }

        static string Unescape(string s)
        {
            return s.Replace("\\n", "\n").Replace("\\N", "\n").Replace("\\,", ",").Replace("\\;", ";").Replace("\\\\", "\\");
        }

        // RFC 5545 line folding: a line starting with a space or tab continues the previous one.
        static IEnumerable<string> Lines(string path)
        {
            string pending = null;
            using (var r = new StreamReader(path, Encoding.UTF8))
            {
                string l;
                while ((l = r.ReadLine()) != null)
                {
                    if (l.Length > 0 && (l[0] == ' ' || l[0] == '\t') && pending != null) { pending += l.Substring(1); continue; }
                    if (pending != null) yield return pending;
                    pending = l;
                }
            }
            if (pending != null) yield return pending;
        }
    }
}
