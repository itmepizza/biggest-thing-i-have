using System;
using System.Collections.Generic;
using System.Text;

namespace Sill
{
    public static class Hotkey
    {
        public const string Default = "Ctrl+Alt+Space";

        public static bool TryParse(string text, out uint mods, out uint vk)
        {
            mods = 0; vk = 0;
            if (string.IsNullOrEmpty(text)) return false;
            string[] raw = text.Split('+');
            if (raw.Length < 2) return false;

            string[] parts = new string[raw.Length];
            for (int i = 0; i < raw.Length; i++)
            {
                parts[i] = raw[i].Trim();
                if (parts[i].Length == 0) return false;
            }

            uint m = 0;
            for (int i = 0; i < parts.Length - 1; i++)
            {
                uint bit;
                string p = parts[i].ToLowerInvariant();
                if (p == "ctrl" || p == "control") bit = 0x2;
                else if (p == "alt") bit = 0x1;
                else if (p == "shift") bit = 0x4;
                else if (p == "win" || p == "windows") bit = 0x8;
                else return false;
                if ((m & bit) != 0) return false;
                m |= bit;
            }
            if (m == 0) return false;

            uint k;
            if (!TryParseKey(parts[parts.Length - 1], out k)) return false;
            mods = m; vk = k;
            return true;
        }

        static bool TryParseKey(string token, out uint vk)
        {
            vk = 0;
            if (string.IsNullOrEmpty(token)) return false;
            string t = token.ToUpperInvariant();
            if (t.Length == 1)
            {
                char c = t[0];
                if (c >= 'A' && c <= 'Z') { vk = (uint)c; return true; }
                if (c >= '0' && c <= '9') { vk = (uint)c; return true; }
                return false;
            }
            if (t.Length >= 2 && t[0] == 'F')
            {
                int n;
                if (int.TryParse(t.Substring(1), out n) && n >= 1 && n <= 24 && t.Substring(1) == n.ToString())
                {
                    vk = (uint)(0x70 + n - 1); return true;
                }
            }
            switch (t)
            {
                case "SPACE": vk = 0x20; return true;
                case "ENTER": case "RETURN": vk = 0x0D; return true;
                case "TAB": vk = 0x09; return true;
                case "BACKSPACE": case "BACK": vk = 0x08; return true;
                case "DELETE": case "DEL": vk = 0x2E; return true;
                case "INSERT": case "INS": vk = 0x2D; return true;
                case "HOME": vk = 0x24; return true;
                case "END": vk = 0x23; return true;
                case "PAGEUP": case "PGUP": vk = 0x21; return true;
                case "PAGEDOWN": case "PGDN": vk = 0x22; return true;
                case "UP": vk = 0x26; return true;
                case "DOWN": vk = 0x28; return true;
                case "LEFT": vk = 0x25; return true;
                case "RIGHT": vk = 0x27; return true;
                case "ESC": case "ESCAPE": vk = 0x1B; return true;
                case "PRINTSCREEN": case "PRTSC": vk = 0x2C; return true;
                case "PAUSE": vk = 0x13; return true;
                case "CAPSLOCK": vk = 0x14; return true;
            }
            return false;
        }

        static string VkName(uint vk)
        {
            if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();
            if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();
            if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x70 + 1).ToString();
            switch (vk)
            {
                case 0x20: return "Space";
                case 0x0D: return "Enter";
                case 0x09: return "Tab";
                case 0x08: return "Backspace";
                case 0x2E: return "Delete";
                case 0x2D: return "Insert";
                case 0x24: return "Home";
                case 0x23: return "End";
                case 0x21: return "PageUp";
                case 0x22: return "PageDown";
                case 0x26: return "Up";
                case 0x28: return "Down";
                case 0x25: return "Left";
                case 0x27: return "Right";
                case 0x1B: return "Esc";
                case 0x2C: return "PrintScreen";
                case 0x13: return "Pause";
                case 0x14: return "CapsLock";
            }
            return "0x" + vk.ToString("X2");
        }

        public static string Format(uint mods, uint vk)
        {
            var sb = new StringBuilder();
            if ((mods & 0x2) != 0) Append(sb, "Ctrl");
            if ((mods & 0x1) != 0) Append(sb, "Alt");
            if ((mods & 0x4) != 0) Append(sb, "Shift");
            if ((mods & 0x8) != 0) Append(sb, "Win");
            Append(sb, VkName(vk));
            return sb.ToString();
        }

        static void Append(StringBuilder sb, string part)
        {
            if (sb.Length > 0) sb.Append(" + ");
            sb.Append(part);
        }

        public static bool TryNormalize(string text, out string canonical)
        {
            canonical = null;
            uint mods, vk;
            if (!TryParse(text, out mods, out vk)) return false;
            canonical = Format(mods, vk).Replace(" + ", "+");
            return true;
        }

        public static string Pretty(string text)
        {
            uint mods, vk;
            if (TryParse(text, out mods, out vk)) return Format(mods, vk);
            return text ?? "";
        }
    }
}
