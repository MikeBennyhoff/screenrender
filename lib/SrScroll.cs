// SrScroll.cs - stitching consecutive captures of a scrolling region into one tall image.
//
// The scrolling itself is the easy half. The half that decides whether the result is
// usable is finding, for each new capture, exactly how much of it the previous capture
// already showed - get that wrong by a few rows and the seam either repeats a line of
// text or eats one, and you will not notice until someone reads the screenshot.
//
// Method: hash each row across a central band (avoiding scrollbars and window edges),
// then find the largest overlap where the tail of A's rows matches the head of B's. Row
// hashing makes the comparison O(rows) per candidate instead of O(pixels).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ScreenRender {

    public class StitchStep {
        public int Index { get; set; }
        public int Overlap { get; set; }        // rows of this capture already shown
        public int Added { get; set; }          // new rows contributed
        public double Confidence { get; set; }  // fraction of rows that matched
        public bool Duplicate { get; set; }     // nothing new: the view stopped moving
    }

    public static class Stitcher {

        /// One hash per row, over the middle 80% of the width. Scrollbars live at the
        /// right edge and change as you scroll; including them would break every match.
        public static ulong[] RowHashes(Bitmap bmp) {
            int x0 = (int)(bmp.Width * 0.10);
            int x1 = (int)(bmp.Width * 0.90);
            if (x1 <= x0) { x0 = 0; x1 = bmp.Width; }

            var hashes = new ulong[bmp.Height];
            var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
            BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try {
                int stride = data.Stride;
                byte[] row = new byte[stride];
                for (int y = 0; y < bmp.Height; y++) {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * stride), row, 0, stride);
                    ulong h = 1469598103934665603UL;               // FNV-1a
                    for (int x = x0; x < x1; x++) {
                        int i = x * 4;
                        h = (h ^ row[i]) * 1099511628211UL;
                        h = (h ^ row[i + 1]) * 1099511628211UL;
                        h = (h ^ row[i + 2]) * 1099511628211UL;
                    }
                    hashes[y] = h;
                }
            } finally { bmp.UnlockBits(data); }
            return hashes;
        }

        /// A coarse per-row signature: mean luminance in 16 buckets across the central
        /// band.
        ///
        /// Exact hashing cannot find a seam in real captures. The same line of text
        /// rendered at a different vertical position is not the same pixels - glyph
        /// grid-fitting and antialiasing depend on where the glyph lands - so byte-equal
        /// rows essentially never recur, and every candidate alignment scores zero.
        /// Averaging into buckets throws away exactly the detail that changes and keeps
        /// the shape of the line, which is what identifies it.
        public static byte[][] RowSignatures(Bitmap bmp) {
            const int buckets = 64;
            int x0 = (int)(bmp.Width * 0.10);
            int x1 = (int)(bmp.Width * 0.90);
            if (x1 - x0 < buckets) { x0 = 0; x1 = bmp.Width; }
            int span = x1 - x0;

            var sigs = new byte[bmp.Height][];
            var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
            BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try {
                int stride = data.Stride;
                byte[] row = new byte[stride];
                var sum = new long[buckets];
                var cnt = new int[buckets];
                for (int y = 0; y < bmp.Height; y++) {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * stride), row, 0, stride);
                    Array.Clear(sum, 0, buckets); Array.Clear(cnt, 0, buckets);
                    for (int x = x0; x < x1; x++) {
                        int i = x * 4;
                        int lum = (row[i + 2] * 54 + row[i + 1] * 183 + row[i] * 19) >> 8;  // BGRA
                        int bkt = ((x - x0) * buckets) / span;
                        if (bkt >= buckets) bkt = buckets - 1;
                        sum[bkt] += lum; cnt[bkt]++;
                    }
                    var sig = new byte[buckets];
                    for (int k = 0; k < buckets; k++) sig[k] = (byte)(cnt[k] > 0 ? sum[k] / cnt[k] : 0);
                    sigs[y] = sig;
                }
            } finally { bmp.UnlockBits(data); }
            return sigs;
        }

        static bool RowsMatch(byte[] a, byte[] b, int tolerance) {
            int diff = 0;
            for (int k = 0; k < a.Length; k++) {
                diff += Math.Abs(a[k] - b[k]);
                if (diff > tolerance) return false;
            }
            return true;
        }

        /// Overlap using the tolerant signatures. Same contract as the exact version.
        public static int FindOverlapSig(byte[][] a, byte[][] b, int minRows, out double confidence) {
            confidence = 0;
            int max = Math.Min(a.Length, b.Length);
            if (minRows < 4) minRows = 4;
            const int tol = 96;          // summed abs difference across 64 buckets

            int bestK = 0; double bestFrac = 0;
            for (int k = max; k >= minRows; k--) {
                int match = 0;
                int aStart = a.Length - k;
                for (int i = 0; i < k; i++) if (RowsMatch(a[aStart + i], b[i], tol)) match++;
                double frac = match / (double)k;
                if (frac >= 0.93) { confidence = frac; return k; }
                if (frac > bestFrac) { bestFrac = frac; bestK = k; }
            }
            confidence = bestFrac;
            return 0;
        }

        /// How many of B's leading rows the tail of A already showed.
        /// Returns 0 when the two do not overlap at all.
        public static int FindOverlap(ulong[] a, ulong[] b, int minRows, out double confidence) {
            confidence = 0;
            int max = Math.Min(a.Length, b.Length);
            if (minRows < 4) minRows = 4;

            // Largest overlap first: a short accidental match is far likelier than a long
            // one, so the biggest plausible alignment is the right one.
            for (int k = max; k >= minRows; k--) {
                int match = 0;
                int aStart = a.Length - k;
                for (int i = 0; i < k; i++) if (a[aStart + i] == b[i]) match++;
                double frac = match / (double)k;
                // Not exact: a caret blinking or a hover highlight changes a few rows
                // between captures, and demanding perfection would reject a good seam.
                if (frac >= 0.95) { confidence = frac; return k; }
            }
            return 0;
        }

        /// Rows at the top and bottom that did NOT change between two captures: the title
        /// bar, ribbon, column headers, status bar.
        ///
        /// This matters more than it sounds. Stitching a whole window is doomed - the new
        /// capture's first rows are its title bar, which can never match the previous
        /// capture's last rows of content, so no overlap is ever found and every seam is
        /// butt-joined with a duplicated screenful. Only the moving band can be stitched.
        public static void StaticBands(ulong[] a, ulong[] b, out int top, out int bottom) {
            int n = Math.Min(a.Length, b.Length);
            top = 0;
            while (top < n && a[top] == b[top]) top++;
            bottom = 0;
            while (bottom < n - top && a[a.Length - 1 - bottom] == b[b.Length - 1 - bottom]) bottom++;

            // A view that did not move at all reads as "everything is static". Refuse the
            // silly answer rather than cropping the content away.
            if (top + bottom >= n - 8) { top = 0; bottom = 0; return; }
            int cap = (int)(n * 0.45);
            if (top > cap) top = cap;
            if (bottom > cap) bottom = cap;
        }

        /// Static bands measured across EVERY consecutive pair, not just the first.
        /// One transient - a hover highlight, a focus change repainting the title bar -
        /// is enough to make a single pair report no static region at all, which then
        /// leaves the chrome in and ruins every seam. A row counts as chrome if it holds
        /// still across most of the pairs.
        public static void StaticBandsMulti(IList<ulong[]> hashes, out int top, out int bottom) {
            top = 0; bottom = 0;
            if (hashes == null || hashes.Count < 2) return;

            int n = int.MaxValue;
            foreach (var h in hashes) n = Math.Min(n, h.Length);
            int pairs = hashes.Count - 1;
            var stable = new int[n];
            for (int p = 0; p < pairs; p++) {
                var a = hashes[p]; var b = hashes[p + 1];
                for (int y = 0; y < n; y++) if (a[y] == b[y]) stable[y]++;
            }

            int need = Math.Max(1, (int)Math.Round(pairs * 0.7));

            // Walk down while the LOCAL NEIGHBOURHOOD is mostly still, rather than
            // demanding an unbroken run. Chrome is not perfectly static - a tab strip
            // animates, a caret blinks in a search box - and one twitchy row inside the
            // title bar would otherwise cut the detected band off at row 2.
            const int win = 24;
            Func<int, bool> mostlyStableAt = start => {
                int end = Math.Min(n, start + win);
                int ok = 0, count = 0;
                for (int y = start; y < end; y++) { count++; if (stable[y] >= need) ok++; }
                return count > 0 && ok >= count * 0.6;
            };
            while (top < n - win && mostlyStableAt(top)) top++;

            Func<int, bool> mostlyStableEndingAt = endExclusive => {
                int start = Math.Max(0, endExclusive - win);
                int ok = 0, count = 0;
                for (int y = start; y < endExclusive; y++) { count++; if (stable[y] >= need) ok++; }
                return count > 0 && ok >= count * 0.6;
            };
            while (bottom < n - top - win && mostlyStableEndingAt(n - bottom)) bottom++;

            if (top + bottom >= n - 8) { top = 0; bottom = 0; return; }
            int cap = (int)(n * 0.45);
            if (top > cap) top = cap;
            if (bottom > cap) bottom = cap;
        }

        /// Appends `next` below `sofar`, dropping the rows they share. Disposes neither.
        public static Bitmap Append(Bitmap sofar, Bitmap next, int overlap) {
            int add = next.Height - overlap;
            if (add <= 0) return null;
            var outp = new Bitmap(Math.Max(sofar.Width, next.Width), sofar.Height + add,
                                  PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(outp)) {
                g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                g.DrawImage(sofar, new Rectangle(0, 0, sofar.Width, sofar.Height),
                            new Rectangle(0, 0, sofar.Width, sofar.Height), GraphicsUnit.Pixel);
                g.DrawImage(next, new Rectangle(0, sofar.Height, next.Width, add),
                            new Rectangle(0, overlap, next.Width, add), GraphicsUnit.Pixel);
            }
            return outp;
        }

        /// Stitches a sequence of captures taken while scrolling downwards.
        /// Stops early when a capture adds nothing - that is the bottom of the content.
        public static Bitmap StitchAll(IList<Bitmap> shots, int minRows, out StitchStep[] steps) {
            var log = new List<StitchStep>();
            if (shots == null || shots.Count == 0) { steps = new StitchStep[0]; return null; }

            Bitmap acc = new Bitmap(shots[0]);
            log.Add(new StitchStep { Index = 0, Overlap = 0, Added = shots[0].Height, Confidence = 1 });
            var accHashes = RowHashes(acc);
            var accSigs = RowSignatures(acc);

            for (int i = 1; i < shots.Count; i++) {
                double conf;
                // Exact first: when consecutive captures really are the same pixels
                // shifted, this is unambiguous. Tolerant matching is only needed when the
                // app re-renders text at the new position, and it is far likelier to be
                // fooled by repetitive content, so it is a fallback and not the default.
                var bh = RowHashes(shots[i]);
                int overlap = FindOverlap(accHashes, bh, minRows, out conf);
                if (overlap == 0) {
                    var bs = RowSignatures(shots[i]);
                    overlap = FindOverlapSig(accSigs, bs, minRows, out conf);
                }

                // No overlap found: the view jumped further than one screen. Butt-join
                // rather than silently dropping content, and say so in the log.
                if (overlap == 0) overlap = 0;

                int add = shots[i].Height - overlap;
                if (add <= 0) {
                    log.Add(new StitchStep { Index = i, Overlap = overlap, Added = 0,
                                             Confidence = conf, Duplicate = true });
                    break;
                }

                var merged = Append(acc, shots[i], overlap);
                acc.Dispose();
                acc = merged;
                accHashes = RowHashes(acc);
                accSigs = RowSignatures(acc);
                log.Add(new StitchStep { Index = i, Overlap = overlap, Added = add, Confidence = conf });
            }

            steps = log.ToArray();
            return acc;
        }
    }
}
