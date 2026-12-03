// SrSecrets.cs - finds likely secrets in OCR output and proposes redactions.
//
// The OCR itself runs in SrOcr.ps1 under Windows PowerShell 5.1 (WinRT reasons, see that
// file). This half is pure text rules over the recognised words, so it lives with the
// renderer and can be called from the CLI and the editor alike.
//
// This SUGGESTS. It is a second pair of eyes, not a guarantee - a screenshot can contain
// a secret that OCR never resolved into text, so an empty result is not proof of safety.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ScreenRender {

    public class OcrWord {
        public string text { get; set; }
        public int x { get; set; }
        public int y { get; set; }
        public int w { get; set; }
        public int h { get; set; }
        public string line { get; set; }
    }

    public class Finding {
        public string Text { get; set; }
        public string Kind { get; set; }         // password, token, connection-string, email, guid, ip
        public string Confidence { get; set; }   // high | medium
        public int X { get; set; }
        public int Y { get; set; }
        public int W { get; set; }
        public int H { get; set; }

        public Ann ToRedaction(int pad) {
            return new Ann {
                type = "redact",
                mode = "solid",
                rect = new float[] { X - pad, Y - pad, W + pad * 2, H + pad * 2 }
            };
        }
    }

    public static class Secrets {

        // A label ending in one of these means the NEXT word on the line is the value.
        static readonly string[] ValueLabels = {
            "password", "passwd", "pwd", "secret", "token", "apikey", "api", "key",
            "clientsecret", "accesskey", "sas", "connectionstring", "conn", "pat"
        };

        // Self-identifying secrets - no label needed.
        static readonly (string Kind, string Confidence, Regex Pattern)[] Patterns = {
            ("token",             "high",   new Regex(@"^(sk|pk)-[A-Za-z0-9\-_]{8,}$", RegexOptions.IgnoreCase)),
            ("token",             "high",   new Regex(@"^gh[pousr]_[A-Za-z0-9]{16,}$")),
            ("token",             "high",   new Regex(@"^xox[baprs]-[A-Za-z0-9\-]{10,}$")),
            ("token",             "high",   new Regex(@"^eyJ[A-Za-z0-9_\-]{10,}(\.[A-Za-z0-9_\-]*)*$")),          // JWT
            ("token",             "high",   new Regex(@"^github_pat_[A-Za-z0-9_]{16,}$")),
            ("password",          "high",   new Regex(@"(password|passwd|pwd|secret|token|api[_\-]?key|client[_\-]?secret|access[_\-]?key)[""']?[:=].+", RegexOptions.IgnoreCase)),
            ("token",             "high",   new Regex(@"^AKIA[0-9A-Z]{12,}$")),               // AWS key id
            ("connection-string", "high",   new Regex(@"(pwd|password)\s*=", RegexOptions.IgnoreCase)),
            ("connection-string", "medium", new Regex(@"(server|data\s*source|initial\s*catalog|account(key|name))\s*=", RegexOptions.IgnoreCase)),
            ("email",             "medium", new Regex(@"^[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}$")),
            ("guid",              "medium", new Regex(@"^\{?[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\}?$", RegexOptions.IgnoreCase)),
            ("ip",                "medium", new Regex(@"^(\d{1,3}\.){3}\d{1,3}$")),
        };

        static string Normalize(string s) {
            return new string((s ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        }

        static bool IsValueLabel(string word) {
            if (string.IsNullOrWhiteSpace(word)) return false;
            // Only treat it as a label when it is punctuated as one ("Password:").
            if (word.IndexOf(':') < 0 && word.IndexOf('=') < 0) return false;
            string n = Normalize(word);
            return ValueLabels.Any(l => n == l || n.EndsWith(l, StringComparison.Ordinal));
        }

        /// Words are assumed to arrive in reading order, which is what Windows OCR gives.
        public static Finding[] Detect(IEnumerable<OcrWord> words) {
            var list = (words ?? Enumerable.Empty<OcrWord>()).Where(w => w != null && !string.IsNullOrWhiteSpace(w.text)).ToList();
            var found = new List<Finding>();
            var claimed = new HashSet<int>();

            for (int i = 0; i < list.Count; i++) {
                var word = list[i];

                // 1. "Password:" followed by a value on the same visual line.
                if (IsValueLabel(word.text)) {
                    for (int j = i + 1; j < list.Count && j <= i + 3; j++) {
                        var next = list[j];
                        // Same line = vertically overlapping and to the right.
                        bool sameLine = Math.Abs(next.y - word.y) <= Math.Max(6, word.h / 2) && next.x >= word.x;
                        if (!sameLine) break;
                        if (next.text == ":" || next.text == "=") continue;
                        if (IsValueLabel(next.text)) continue;      // "API key:" - keep looking
                        if (claimed.Contains(j)) break;
                        found.Add(new Finding {
                            Text = next.text, Kind = "password", Confidence = "high",
                            X = next.x, Y = next.y, W = next.w, H = next.h
                        });
                        claimed.Add(j);
                        break;
                    }
                    continue;
                }

                // "Password : value" - the colon read as its own word.
                if (i + 1 < list.Count && (list[i + 1].text == ":" || list[i + 1].text == "=") && IsValueLabel(word.text + ":")) {
                    if (i + 2 < list.Count && Math.Abs(list[i + 2].y - word.y) <= Math.Max(6, word.h / 2) && !claimed.Contains(i + 2)) {
                        var value = list[i + 2];
                        found.Add(new Finding { Text = value.text, Kind = "password", Confidence = "high", X = value.x, Y = value.y, W = value.w, H = value.h });
                        claimed.Add(i + 2);
                    }
                    continue;
                }

                // 2. Self-identifying patterns.
                if (claimed.Contains(i)) continue;
                foreach (var p in Patterns) {
                    if (!p.Pattern.IsMatch(word.text)) continue;
                    found.Add(new Finding {
                        Text = word.text, Kind = p.Kind, Confidence = p.Confidence,
                        X = word.x, Y = word.y, W = word.w, H = word.h
                    });
                    claimed.Add(i);
                    break;
                }
            }
            return found.ToArray();
        }

        public static OcrWord[] ParseOcrJson(string json) {
            using (var doc = JsonDocument.Parse(json)) {
                JsonElement ok;
                if (doc.RootElement.TryGetProperty("ok", out ok) && ok.ValueKind == JsonValueKind.False) {
                    JsonElement err;
                    string msg = doc.RootElement.TryGetProperty("error", out err) ? err.GetString() : "unknown error";
                    throw new InvalidOperationException("OCR failed: " + msg);
                }
                JsonElement words;
                if (!doc.RootElement.TryGetProperty("words", out words)) return new OcrWord[0];
                return JsonSerializer.Deserialize<OcrWord[]>(words.GetRawText(),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new OcrWord[0];
            }
        }

        /// Findings -> redaction annotations, merged where they overlap so adjacent words
        /// of one secret become a single block.
        public static Ann[] ToRedactions(IEnumerable<Finding> findings, int pad) {
            var rects = (findings ?? Enumerable.Empty<Finding>())
                .Select(f => new float[] { f.X - pad, f.Y - pad, f.W + pad * 2, f.H + pad * 2 })
                .ToList();

            bool merged = true;
            while (merged) {
                merged = false;
                for (int i = 0; i < rects.Count && !merged; i++)
                    for (int j = i + 1; j < rects.Count && !merged; j++) {
                        var a = new System.Drawing.RectangleF(rects[i][0], rects[i][1], rects[i][2], rects[i][3]);
                        var b = new System.Drawing.RectangleF(rects[j][0], rects[j][1], rects[j][2], rects[j][3]);
                        if (!a.IntersectsWith(b)) continue;
                        var u = System.Drawing.RectangleF.Union(a, b);
                        rects[i] = new[] { u.X, u.Y, u.Width, u.Height };
                        rects.RemoveAt(j);
                        merged = true;
                    }
            }
            return rects.Select(r => new Ann { type = "redact", mode = "solid", rect = r }).ToArray();
        }
    }
}
