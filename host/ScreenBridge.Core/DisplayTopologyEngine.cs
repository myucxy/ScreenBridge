using System.Drawing;
using System.Security.Cryptography;
using System.Text;

namespace ScreenBridge;

readonly record struct DisplayRect(int X, int Y, int Width, int Height)
{
    internal int Right => X + Width;
    internal int Bottom => Y + Height;
    internal double CenterX => X + Width / 2.0;
    internal double CenterY => Y + Height / 2.0;

    internal bool Intersects(DisplayRect other) =>
        X < other.Right && Right > other.X && Y < other.Bottom && Bottom > other.Y;

    internal int SharedVerticalEdge(DisplayRect other)
    {
        if (Right != other.X && X != other.Right) return 0;
        return Math.Max(0, Math.Min(Bottom, other.Bottom) - Math.Max(Y, other.Y));
    }

    internal int SharedHorizontalEdge(DisplayRect other)
    {
        if (Bottom != other.Y && Y != other.Bottom) return 0;
        return Math.Max(0, Math.Min(Right, other.Right) - Math.Max(X, other.X));
    }

    internal static int MinimumVerticalOverlap(int heightA, int heightB) =>
        Math.Min(64, Math.Max(1, Math.Min(heightA, heightB) / 2));

    internal static int MinimumHorizontalOverlap(int widthA, int widthB) =>
        Math.Min(64, Math.Max(1, Math.Min(widthA, widthB) / 2));

    internal bool TouchesSufficiently(DisplayRect other) =>
        SharedVerticalEdge(other) >= MinimumVerticalOverlap(Height, other.Height) ||
        SharedHorizontalEdge(other) >= MinimumHorizontalOverlap(Width, other.Width);

    internal static DisplayRect FromRectangle(Rectangle rect) => new(rect.X, rect.Y, rect.Width, rect.Height);
}

sealed record LayoutKey(string DeviceId, string ReceiverFingerprint, string Connector, string? EdidSha256);

sealed record PhysicalAnchor(string Id, DisplayRect Rect, bool Primary);

sealed record MovableDisplay(string Id, DisplayRect Preferred, bool HasSavedPosition);

sealed record ResolvedDisplay(string Id, DisplayRect Rect);

sealed record SnapGuide(bool Vertical, int Coord, int Start, int End);

sealed record SnapResult(int X, int Y, IReadOnlyList<SnapGuide> Guides);

static class DisplayTopologyEngine
{
    internal static string ComputePhysicalContextKey(IEnumerable<PhysicalAnchor> physicals)
    {
        var ordered = physicals
            .OrderByDescending(p => p.Primary)
            .ThenBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Rect.X)
            .ThenBy(p => p.Rect.Y)
            .ThenBy(p => p.Rect.Width)
            .ThenBy(p => p.Rect.Height);

        var sb = new StringBuilder();
        foreach (var p in ordered)
        {
            if (sb.Length > 0) sb.Append('|');
            sb.Append(p.Id.Trim().ToLowerInvariant())
              .Append(':')
              .Append(p.Rect.X).Append(',')
              .Append(p.Rect.Y).Append(',')
              .Append(p.Rect.Width).Append('x')
              .Append(p.Rect.Height).Append(':')
              .Append(p.Primary ? '1' : '0');
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    internal static bool MatchesReceiver(DisplayLayoutEntry entry, string? deviceId, string? fingerprint)
    {
        if (!string.IsNullOrWhiteSpace(deviceId) && !string.IsNullOrWhiteSpace(entry.DeviceId) &&
            StringComparer.OrdinalIgnoreCase.Equals(entry.DeviceId, deviceId))
            return true;
        if (!string.IsNullOrWhiteSpace(fingerprint) && !string.IsNullOrWhiteSpace(entry.ReceiverFingerprint) &&
            StringComparer.OrdinalIgnoreCase.Equals(entry.ReceiverFingerprint, fingerprint))
            return true;
        return false;
    }

    internal static int MatchEntry(
        LayoutKey key,
        bool sharedEdid,
        IReadOnlyList<DisplayLayoutEntry> entries,
        IReadOnlySet<int> claimed,
        int sameReceiverEdidCount)
    {
        // Pass 1: exact receiver + connector + EDID match.
        for (var i = 0; i < entries.Count; i++)
        {
            if (claimed.Contains(i)) continue;
            var entry = entries[i];
            if (!MatchesReceiver(entry, key.DeviceId, key.ReceiverFingerprint)) continue;
            if (!StringComparer.Ordinal.Equals(entry.Connector, key.Connector)) continue;
            if (SameEdid(entry.EdidSha256, key.EdidSha256)) return i;
        }

        // Pass 2: same receiver + unique non-shared EDID (monitor cable swapped between ports).
        if (!sharedEdid && !string.IsNullOrWhiteSpace(key.EdidSha256) && sameReceiverEdidCount == 1)
        {
            var matchIndex = -1;
            var matchCount = 0;
            for (var i = 0; i < entries.Count; i++)
            {
                if (claimed.Contains(i)) continue;
                var entry = entries[i];
                if (!MatchesReceiver(entry, key.DeviceId, key.ReceiverFingerprint)) continue;
                if (!string.IsNullOrWhiteSpace(entry.EdidSha256) &&
                    StringComparer.OrdinalIgnoreCase.Equals(entry.EdidSha256, key.EdidSha256))
                {
                    matchIndex = i;
                    matchCount++;
                }
            }
            if (matchCount == 1) return matchIndex;
        }

        // Pass 3: same receiver + connector when EDID is absent on either side (e.g., virtual/generic monitor).
        for (var i = 0; i < entries.Count; i++)
        {
            if (claimed.Contains(i)) continue;
            var entry = entries[i];
            if (!MatchesReceiver(entry, key.DeviceId, key.ReceiverFingerprint)) continue;
            if (!StringComparer.Ordinal.Equals(entry.Connector, key.Connector)) continue;
            if (string.IsNullOrWhiteSpace(entry.EdidSha256) || string.IsNullOrWhiteSpace(key.EdidSha256))
                return i;
        }

        return -1;
    }

    static bool SameEdid(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) && string.IsNullOrWhiteSpace(b)) return true;
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        return StringComparer.OrdinalIgnoreCase.Equals(a, b);
    }

    internal static DisplayRect PlaceDefaultRight(int width, int height, IReadOnlyList<DisplayRect> placed, DisplayRect primary)
    {
        if (placed.Count == 0)
            return new DisplayRect(primary.Right, primary.Y, width, height);

        var rightmost = placed
            .OrderByDescending(r => r.Right)
            .ThenBy(r => Math.Abs(r.Y - primary.Y))
            .ThenBy(r => r.Y)
            .First();

        var x = rightmost.Right;
        var minOverlap = DisplayRect.MinimumVerticalOverlap(height, rightmost.Height);
        var minY = rightmost.Y - height + minOverlap;
        var maxY = rightmost.Bottom - minOverlap;
        var y = minY <= maxY ? Math.Clamp(primary.Y, minY, maxY) : rightmost.Y;
        return new DisplayRect(x, y, width, height);
    }

    internal static IReadOnlyList<ResolvedDisplay> ResolveAndCompact(
        IReadOnlyList<DisplayRect> fixedAnchors,
        DisplayRect primary,
        IReadOnlyList<MovableDisplay> movables)
    {
        var placed = new List<DisplayRect>(fixedAnchors.Count + movables.Count);
        if (fixedAnchors.Count > 0) placed.AddRange(fixedAnchors);
        else placed.Add(primary);

        var resolved = new Dictionary<string, DisplayRect>(movables.Count, StringComparer.Ordinal);

        var saved = movables
            .Where(m => m.HasSavedPosition)
            .OrderBy(m => DistanceSquared(m.Preferred, primary))
            .ThenBy(m => m.Preferred.X)
            .ThenBy(m => m.Preferred.Y)
            .ThenBy(m => m.Id, StringComparer.Ordinal)
            .ToArray();

        foreach (var item in saved)
        {
            var rect = ResolveSingle(item.Preferred, placed, primary);
            placed.Add(rect);
            resolved[item.Id] = rect;
        }

        var unseen = movables
            .Where(m => !m.HasSavedPosition)
            .OrderBy(m => m.Id, StringComparer.Ordinal)
            .ToArray();

        foreach (var item in unseen)
        {
            var rect = PlaceDefaultRight(item.Preferred.Width, item.Preferred.Height, placed, primary);
            placed.Add(rect);
            resolved[item.Id] = rect;
        }

        return movables.Select(m => new ResolvedDisplay(m.Id, resolved[m.Id])).ToArray();
    }

    static DisplayRect ResolveSingle(DisplayRect preferred, IReadOnlyList<DisplayRect> placed, DisplayRect primary)
    {
        if (IsValidPlacement(preferred, placed))
            return preferred;

        DisplayRect? best = null;
        double bestDistSq = double.MaxValue;

        void Consider(int cx, int cy, DisplayRect anchor)
        {
            var candidate = new DisplayRect(cx, cy, preferred.Width, preferred.Height);
            if (!candidate.TouchesSufficiently(anchor)) return;
            if (IntersectsAny(candidate, placed)) return;
            var distSq = PointDistanceSquared(cx, cy, preferred.X, preferred.Y);
            if (best is null ||
                distSq < bestDistSq ||
                (distSq == bestDistSq && CompareCandidateTieBreak(candidate, best.Value, preferred) < 0))
            {
                best = candidate;
                bestDistSq = distSq;
            }
        }

        var w = preferred.Width;
        var h = preferred.Height;

        foreach (var anchor in placed)
        {
            // Left and Right abutment candidates
            var minOverlapY = DisplayRect.MinimumVerticalOverlap(h, anchor.Height);
            var minY = anchor.Y - h + minOverlapY;
            var maxY = anchor.Bottom - minOverlapY;
            if (minY <= maxY)
            {
                var clampedY = Math.Clamp(preferred.Y, minY, maxY);
                var yCandidates = new HashSet<int>
                {
                    clampedY,
                    Math.Clamp(anchor.Y, minY, maxY),
                    Math.Clamp(anchor.Bottom - h, minY, maxY),
                    Math.Clamp(anchor.Y + (anchor.Height - h) / 2, minY, maxY),
                    minY,
                    maxY
                };

                foreach (var sideX in new[] { anchor.Right, anchor.X - w })
                {
                    // Also add slide-past-blocker Y values so a nearby neighbor doesn't block a valid side.
                    foreach (var other in placed)
                    {
                        if (sideX < other.Right && sideX + w > other.X)
                        {
                            var above = other.Y - h;
                            if (above >= minY && above <= maxY) yCandidates.Add(above);
                            var below = other.Bottom;
                            if (below >= minY && below <= maxY) yCandidates.Add(below);
                        }
                    }

                    foreach (var cy in yCandidates)
                        Consider(sideX, cy, anchor);
                }
            }

            // Top and Bottom abutment candidates
            var minOverlapX = DisplayRect.MinimumHorizontalOverlap(w, anchor.Width);
            var minX = anchor.X - w + minOverlapX;
            var maxX = anchor.Right - minOverlapX;
            if (minX <= maxX)
            {
                var clampedX = Math.Clamp(preferred.X, minX, maxX);
                var xCandidates = new HashSet<int>
                {
                    clampedX,
                    Math.Clamp(anchor.X, minX, maxX),
                    Math.Clamp(anchor.Right - w, minX, maxX),
                    Math.Clamp(anchor.X + (anchor.Width - w) / 2, minX, maxX),
                    minX,
                    maxX
                };

                foreach (var sideY in new[] { anchor.Bottom, anchor.Y - h })
                {
                    foreach (var other in placed)
                    {
                        if (sideY < other.Bottom && sideY + h > other.Y)
                        {
                            var left = other.X - w;
                            if (left >= minX && left <= maxX) xCandidates.Add(left);
                            var right = other.Right;
                            if (right >= minX && right <= maxX) xCandidates.Add(right);
                        }
                    }

                    foreach (var cx in xCandidates)
                        Consider(cx, sideY, anchor);
                }
            }
        }

        return best ?? PlaceDefaultRight(w, h, placed, primary);
    }

    internal static bool IsValidPlacement(DisplayRect candidate, IReadOnlyList<DisplayRect> placed)
    {
        if (IntersectsAny(candidate, placed)) return false;
        foreach (var other in placed)
            if (candidate.TouchesSufficiently(other)) return true;
        return false;
    }

    static bool IntersectsAny(DisplayRect candidate, IReadOnlyList<DisplayRect> placed)
    {
        foreach (var other in placed)
            if (candidate.Intersects(other)) return true;
        return false;
    }

    static double DistanceSquared(DisplayRect a, DisplayRect b)
    {
        var dx = a.CenterX - b.CenterX;
        var dy = a.CenterY - b.CenterY;
        return dx * dx + dy * dy;
    }

    static double PointDistanceSquared(int x1, int y1, int x2, int y2)
    {
        double dx = x1 - x2;
        double dy = y1 - y2;
        return dx * dx + dy * dy;
    }

    static int CompareCandidateTieBreak(DisplayRect a, DisplayRect b, DisplayRect preferred)
    {
        var dy = Math.Abs(a.Y - preferred.Y).CompareTo(Math.Abs(b.Y - preferred.Y));
        if (dy != 0) return dy;
        var dx = Math.Abs(a.X - preferred.X).CompareTo(Math.Abs(b.X - preferred.X));
        if (dx != 0) return dx;
        var xCmp = a.X.CompareTo(b.X);
        return xCmp != 0 ? xCmp : a.Y.CompareTo(b.Y);
    }

    internal static SnapResult SnapDrag(
        int rawX,
        int rawY,
        int width,
        int height,
        IReadOnlyList<DisplayRect> others,
        double canvasScale)
    {
        if (others.Count == 0)
            return new SnapResult(rawX, rawY, []);

        var threshold = Math.Max(8, (int)Math.Round(20.0 / Math.Max(0.01, canvasScale)));

        int bestX = rawX;
        int bestXDelta = threshold + 1;
        int xGuideCoord = 0;
        DisplayRect? xGuideOther = null;

        int bestY = rawY;
        int bestYDelta = threshold + 1;
        int yGuideCoord = 0;
        DisplayRect? yGuideOther = null;

        void TrySnapX(int candidateX, int guideCoord, DisplayRect other)
        {
            var delta = Math.Abs(candidateX - rawX);
            if (delta < bestXDelta)
            {
                bestXDelta = delta;
                bestX = candidateX;
                xGuideCoord = guideCoord;
                xGuideOther = other;
            }
        }

        void TrySnapY(int candidateY, int guideCoord, DisplayRect other)
        {
            var delta = Math.Abs(candidateY - rawY);
            if (delta < bestYDelta)
            {
                bestYDelta = delta;
                bestY = candidateY;
                yGuideCoord = guideCoord;
                yGuideOther = other;
            }
        }

        foreach (var other in others)
        {
            // X snaps: abut right/left, align left/right/center
            TrySnapX(other.Right, other.Right, other);
            TrySnapX(other.X - width, other.X, other);
            TrySnapX(other.X, other.X, other);
            TrySnapX(other.Right - width, other.Right, other);
            TrySnapX(other.X + (other.Width - width) / 2, other.X + other.Width / 2, other);
        }

        foreach (var other in others)
        {
            // Y snaps: abut bottom/top, align top/bottom/center
            TrySnapY(other.Bottom, other.Bottom, other);
            TrySnapY(other.Y - height, other.Y, other);
            TrySnapY(other.Y, other.Y, other);
            TrySnapY(other.Bottom - height, other.Bottom, other);
            TrySnapY(other.Y + (other.Height - height) / 2, other.Y + other.Height / 2, other);
        }

        var guides = new List<SnapGuide>(2);
        if (xGuideOther is { } xo)
            guides.Add(new SnapGuide(Vertical: true, xGuideCoord, Math.Min(bestY, xo.Y), Math.Max(bestY + height, xo.Bottom)));
        if (yGuideOther is { } yo)
            guides.Add(new SnapGuide(Vertical: false, yGuideCoord, Math.Min(bestX, yo.X), Math.Max(bestX + width, yo.Right)));

        return new SnapResult(bestX, bestY, guides);
    }
}
