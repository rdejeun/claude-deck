using SkiaSharp;

namespace ClaudeDeck.Core.Rendering;

/// <summary>
/// Animation de démarrage (3 s) sur les six touches. Un signal de monitoring parcourt chaque rangée ; derrière lui, chaque
/// touche s'ouvre sur une matière qui s'anime (nervures, tracé à l'encre sur papier, écailles, lamelles, réseau de lumières,
/// coquille mouchetée), puis fond vers son affichage normal.
/// Tout est calculé à partir du temps écoulé : si la liaison USB est lente, des images sautent sans ralentir l'animation.
/// </summary>
public sealed class StartupAnimation : IDisposable
{
    public const int DurationMs = 3000;
    /// <summary>Début du fondu vers l'affichage normal.</summary>
    public const int HandoverMs = 2420;

    // Une rangée = 288 px, bords physiques de 24 px entre les touches compris : le signal garde sa vitesse d'une touche à l'autre.
    private const int Key = 80, Gap = 24, Pitch = Key + Gap, Columns = 3, Keys = 6;
    private const float RowWidth = Columns * Key + 2 * Gap;
    private const float SweepMs = 950, RowDelayMs = 260, OpenMs = 460;

    private static readonly SKColor Ink = new(0x14, 0x14, 0x13), Ivory = new(0xFA, 0xF9, 0xF5), Clay = new(0xE2, 0x7B, 0x55);

    private readonly List<(SKPath Path, float Start, float Width)> _veins = [];
    private readonly List<(SKPoint At, float Start)> _nodes = [];
    private readonly List<(SKPoint At, float Size, float Start, bool Warm)> _lights = [];
    private readonly List<(SKPoint A, SKPoint B, float Start)> _links = [];
    private readonly List<(SKPoint At, float Rx, float Ry, float Angle, float Start, byte Shade)> _speckles = [];
    private readonly List<(SKPoint At, byte Alpha)> _grain = [];
    private readonly SKPath _plot = new();

    public StartupAnimation()
    {
        var rnd = new Random(56);
        float Next(float from, float to) => from + (float)rnd.NextDouble() * (to - from);

        BuildVeins(rnd);
        for (var i = 0; i < 90; i++) _grain.Add((new SKPoint(Next(0, Key), Next(0, Key)), (byte)rnd.Next(14, 46)));

        // Lumières espacées, reliées à leurs plus proches voisines.
        for (var tries = 0; _lights.Count < 17 && tries < 400; tries++)
        {
            var at = new SKPoint(Next(6, 74), Next(6, 74));
            if (_lights.Any(l => SKPoint.Distance(l.At, at) < 13)) continue;
            _lights.Add((at, Next(1.3f, 2.5f), Next(0, 1), rnd.Next(4) != 0));
        }
        foreach (var l in _lights)
            foreach (var n in _lights.Where(n => n.At != l.At).OrderBy(n => SKPoint.Distance(n.At, l.At)).Take(2))
                _links.Add((l.At, n.At, Math.Max(l.Start, n.Start)));

        for (var i = 0; i < 74; i++)
        {
            var big = i < 12;
            var r = big ? Next(3f, 6.5f) : Next(.7f, 2.4f);
            _speckles.Add((new SKPoint(Next(0, Key), Next(0, Key)), r, r * Next(.5f, .9f), Next(0, 180), Next(0, 1), (byte)rnd.Next(3)));
        }

        ReadOnlySpan<float> plot = [60, 52, 57, 41, 47, 33, 39, 20, 27, 14];
        for (var i = 0; i < plot.Length; i++)
        {
            var x = 13 + i * 6.6f;
            if (i == 0) _plot.MoveTo(x, plot[i]); else _plot.LineTo(x, plot[i]);
        }
    }

    /// <param name="ms">Temps écoulé depuis le début.</param>
    /// <param name="live">Affichage normal des six touches, pour le fondu final ; null avant <see cref="HandoverMs"/>.</param>
    public KeyImage[] Render(double ms, IReadOnlyList<KeyImage>? live = null)
    {
        var images = new KeyImage[Keys];
        using var bitmap = new SKBitmap(new SKImageInfo(Key, Key, SKColorType.Rgba8888, SKAlphaType.Premul));
        for (var k = 0; k < Keys; k++)
        {
            var (col, row) = (k % Columns, k / Columns);
            using (var c = new SKCanvas(bitmap)) DrawKey(c, k, (float)ms - row * RowDelayMs);
            var rgba = bitmap.Bytes;

            // Fondu dans le sens du signal.
            var fade = Ease((float)(ms - HandoverMs - col * 90 - row * 70) / 300f);
            if (fade > 0 && live is not null && live[k].Size == Key)
            {
                var target = live[k].Rgba;
                for (var i = 0; i < rgba.Length; i++) rgba[i] = (byte)MathF.Round(rgba[i] + (target[i] - rgba[i]) * fade);
            }
            images[k] = new KeyImage(Key, rgba);
        }
        return images;
    }

    /// <param name="t">Temps propre à la rangée : le signal y entre à 0.</param>
    private void DrawKey(SKCanvas c, int key, float t)
    {
        c.Clear(Ink);
        var left = key % Columns * Pitch;
        float Passed(float x) => t - (left + x + 8) / (RowWidth + 16) * SweepMs; // temps depuis le passage du signal en x

        if (Passed(0) > 0)
        {
            // La matière s'ouvre derrière le signal, de part et d'autre de la ligne.
            using var opening = new SKPath();
            opening.MoveTo(0, Key / 2f);
            for (var x = 0; x <= Key; x += 4) opening.LineTo(x, Key / 2f - 41 * Ease(Passed(x) / OpenMs));
            for (var x = Key; x >= 0; x -= 4) opening.LineTo(x, Key / 2f + 41 * Ease(Passed(x) / OpenMs));
            opening.Close();
            c.Save();
            c.ClipPath(opening, antialias: true);
            // Temps propre à la matière : 0 à l'arrivée du signal sur la touche.
            var local = t - left / RowWidth * SweepMs;
            switch (key)
            {
                case 0: DrawLeaf(c, local); break;
                case 1: DrawPaper(c, local); break;
                case 2: DrawScales(c, local); break;
                case 3: DrawGills(c, local); break;
                case 4: DrawLights(c, local); break;
                default: DrawShell(c, local); break;
            }
            c.Restore();
        }
        DrawSignal(c, left, t);
    }

    // ───── Nervures blanches sur cyanotype, qui poussent comme un réseau de neurones ─────

    private void BuildVeins(Random rnd)
    {
        static SKPath Curve(SKPoint a, SKPoint b, float bend)
        {
            var p = new SKPath();
            p.MoveTo(a);
            p.QuadTo((a.X + b.X) / 2 - (b.Y - a.Y) * bend, (a.Y + b.Y) / 2 + (b.X - a.X) * bend, b.X, b.Y);
            return p;
        }

        SKPoint a = new(12, 88), b = new(60, -8);
        _veins.Add((Curve(a, b, .05f), 0f, 2.8f));
        for (var i = 1; i <= 7; i++)
        {
            var f = i / 8f;
            var from = new SKPoint(a.X + (b.X - a.X) * f, a.Y + (b.Y - a.Y) * f);
            _nodes.Add((from, f * .5f));
            foreach (var side in new[] { -1, 1 })
            {
                var angle = MathF.Atan2(b.Y - a.Y, b.X - a.X) + side * (.85f + (float)rnd.NextDouble() * .25f);
                var len = 34 + (float)rnd.NextDouble() * 16;
                var to = new SKPoint(from.X + MathF.Cos(angle) * len, from.Y + MathF.Sin(angle) * len);
                _veins.Add((Curve(from, to, side * -.1f), f * .4f, 1.5f));
                for (var j = 1; j <= 3; j++)
                {
                    var mid = new SKPoint(from.X + (to.X - from.X) * j / 4f, from.Y + (to.Y - from.Y) * j / 4f);
                    var a2 = angle + (j % 2 == 0 ? 1 : -1) * 1f;
                    _veins.Add((Curve(mid, new SKPoint(mid.X + MathF.Cos(a2) * 11, mid.Y + MathF.Sin(a2) * 11), .1f), f * .4f + .2f, .8f));
                    if (j == 2) _nodes.Add((mid, f * .4f + .25f));
                }
            }
        }
    }

    private void DrawLeaf(SKCanvas c, float t)
    {
        c.Clear(new SKColor(0x0F, 0x58, 0x96));
        DrawGrain(c, Ivory);
        var grow = Math.Clamp((t - 100) / 1500, 0, 1);
        foreach (var (path, start, width) in _veins)
        {
            var part = Ease((grow - start) / .4f);
            if (part <= 0) continue;
            using var measure = new SKPathMeasure(path);
            using var shown = new SKPath();
            measure.GetSegment(0, measure.Length * part, shown, true);
            using var line = Stroke(Ivory.WithAlpha((byte)(width > 1 ? 245 : 160)), width);
            c.DrawPath(shown, line);
        }
        foreach (var (at, start) in _nodes)
        {
            // Chaque nœud s'éclaire au passage de la croissance.
            var pulse = Pulse((grow - start - .1f) / .45f);
            if (pulse <= 0) continue;
            using var dot = new SKPaint { Color = Ivory.WithAlpha((byte)(255 * pulse)), IsAntialias = true };
            c.DrawCircle(at, 1.2f + 2.2f * pulse, dot);
        }
    }

    // ───── Papier jaune : une courbe de mesure tracée à l'encre ─────

    private void DrawPaper(SKCanvas c, float t)
    {
        c.Clear(new SKColor(0xEC, 0xBF, 0x33));
        DrawGrain(c, new SKColor(0x6B, 0x4A, 0x08));
        var ink = new SKColor(0x1C, 0x18, 0x10);
        using (var fine = Stroke(ink.WithAlpha(190), 1f))
        {
            var axis = Ease((t - 150) / 400);
            c.DrawLine(10, 68, 10, 68 - 58 * axis, fine);
            c.DrawLine(10, 68, 10 + 63 * axis, 68, fine);
            for (var i = 1; i <= 9; i++)
                if (axis > i / 9.5f) c.DrawLine(10 + i * 6.6f, 68, 10 + i * 6.6f, i % 3 == 0 ? 73 : 71, fine);
        }
        var drawn = Ease((t - 350) / 1150);
        if (drawn <= 0) return;
        using var measure = new SKPathMeasure(_plot);
        using var shown = new SKPath();
        measure.GetSegment(0, measure.Length * drawn, shown, true);
        using (var pen = Stroke(ink, 2.4f)) c.DrawPath(shown, pen);
        measure.GetPosition(measure.Length * drawn, out var tip);
        using var dot = new SKPaint { Color = new SKColor(0xC8, 0x3E, 0x1C), IsAntialias = true };
        c.DrawCircle(tip, 3.4f, dot);
    }

    // ───── Écailles vert et or, balayées par un reflet ─────

    private static void DrawScales(SKCanvas c, float t)
    {
        c.Clear(new SKColor(0x0D, 0x24, 0x10));
        var sweep = -30 + 200 * Math.Clamp((t - 150) / 1500, 0, 1);
        using var scale = new SKPaint { IsAntialias = true };
        for (var row = 0; row < 11; row++)
            for (var i = -1; i < 10; i++)
            {
                var x = (i + (row % 2) * .5f) * 9.4f;
                var y = row * 8f + 3f * MathF.Sin(x / 26f);
                var light = MathF.Exp(-MathF.Pow((x + y * .7f - sweep) / 24f, 2));
                var vary = .5f + .5f * MathF.Sin(row * 1.7f + i * 2.3f);
                scale.Color = Mix(Mix(new SKColor(0x1F, 0x5E, 0x26), new SKColor(0x92, 0x8C, 0x1E), vary), new SKColor(0xFF, 0xE2, 0x80), light);
                c.DrawOval(x, y, 4f, 3.3f, scale);
            }
    }

    // ───── Lamelles orangées qui ondulent ─────

    private static void DrawGills(SKCanvas c, float t)
    {
        c.Clear(new SKColor(0x3E, 0x0F, 0x06));
        var time = t / 420f;
        for (var i = -5; i <= 5; i++)
        {
            // Éventail vu de près : les lamelles s'écartent vers le haut.
            float X(float y, float shift) => 40 + (i + shift) * (4.2f + (Key - y) * .1f) + 2.6f * MathF.Sin(y / 13f + i * .9f + time);
            using var blade = new SKPath();
            for (var y = -2f; y <= Key + 2; y += 4) { if (y < 0) blade.MoveTo(X(y, -.36f), y); else blade.LineTo(X(y, -.36f), y); }
            for (var y = Key + 2f; y >= -2; y -= 4) blade.LineTo(X(y, .36f), y);
            blade.Close();
            var lit = .5f + .5f * MathF.Sin(i * .8f - time * 1.3f);
            using var fill = new SKPaint { Color = Mix(new SKColor(0xA8, 0x3A, 0x16), new SKColor(0xF0, 0x8A, 0x55), lit), IsAntialias = true };
            c.DrawPath(blade, fill);
        }
    }

    // ───── Nuit : des lumières s'allument et se relient ─────

    private void DrawLights(SKCanvas c, float t)
    {
        c.Clear(new SKColor(0x0B, 0x10, 0x1E));
        foreach (var (a, b, start) in _links)
        {
            var part = Ease((t - 350 - start * 800) / 350);
            if (part <= 0) continue;
            using var line = Stroke(new SKColor(0x7F, 0xA6, 0xD8, 120), 1f);
            c.DrawLine(a.X, a.Y, a.X + (b.X - a.X) * part, a.Y + (b.Y - a.Y) * part, line);
        }
        foreach (var (at, size, start, warm) in _lights)
        {
            var on = Ease((t - 120 - start * 800) / 160);
            if (on <= 0) continue;
            var breathe = .8f + .2f * MathF.Sin(t / 170f + start * 12);
            using var halo = new SKPaint { Color = (warm ? Clay : Ivory).WithAlpha((byte)(85 * on * breathe)), IsAntialias = true };
            c.DrawCircle(at, size * 2.5f, halo);
            using var dot = new SKPaint { Color = (warm ? new SKColor(0xFF, 0xB0, 0x86) : Ivory).WithAlpha((byte)(255 * on)), IsAntialias = true };
            c.DrawCircle(at, size, dot);
        }
    }

    // ───── Coquille claire dont les mouchetures apparaissent ─────

    private void DrawShell(SKCanvas c, float t)
    {
        c.Clear(new SKColor(0xDC, 0xCB, 0xAC));
        DrawGrain(c, new SKColor(0x5A, 0x44, 0x2C));
        foreach (var (at, rx, ry, angle, start, shade) in _speckles)
        {
            var on = Ease((t - 150 - start * 1100) / 220);
            if (on <= 0) continue;
            using var p = new SKPaint
            {
                IsAntialias = true,
                Color = shade switch { 0 => new SKColor(0x3B, 0x2C, 0x20), 1 => new SKColor(0x7A, 0x5B, 0x3C), _ => new SKColor(0x5F, 0x74, 0x7C) },
            };
            c.Save();
            c.Translate(at);
            c.RotateDegrees(angle);
            c.DrawOval(0, 0, rx * on, ry * on, p);
            c.Restore();
        }
    }

    private void DrawGrain(SKCanvas c, SKColor color)
    {
        using var p = new SKPaint();
        foreach (var (at, alpha) in _grain)
        {
            p.Color = color.WithAlpha(alpha);
            c.DrawRect(at.X, at.Y, 1.2f, 1.2f, p);
        }
    }

    // ───── Signal de monitoring ─────

    private static void DrawSignal(SKCanvas c, float left, float t)
    {
        if (t <= 0) return;
        var head = -8 + (RowWidth + 16) * Math.Min(1, t / SweepMs) - left;
        // La trace s'efface derrière la tête, pour laisser la place à la matière.
        const float tail = 120;
        for (var x = Math.Max(0, head - tail); x < Math.Min(head, Key); x += 2)
        {
            var strength = 1 - (head - x) / tail;
            if (t > SweepMs) strength -= (t - SweepMs) / 300;
            if (strength <= 0) continue;
            float x2 = Math.Min(x + 2, head), y = Key / 2f + Beat(x), y2 = Key / 2f + Beat(x2);
            using var line = Stroke(Mix(Clay, Ivory, strength * strength).WithAlpha((byte)(255 * strength)), 2.8f);
            c.DrawLine(x, y, x2, y2, line);
        }
        if (head is < -4 or > Key + 4) return;
        using var dot = new SKPaint { Color = Ivory, IsAntialias = true };
        c.DrawCircle(head, Key / 2f + Beat(head), 3.8f, dot);
    }

    /// <summary>Un battement au centre de la touche.</summary>
    private static float Beat(float x)
    {
        var d = x - Key / 2f;
        return -28 * MathF.Exp(-d * d / 14) + 13 * MathF.Exp(-(d - 8) * (d - 8) / 12) + 6 * MathF.Exp(-(d + 8) * (d + 8) / 14);
    }

    private static SKPaint Stroke(SKColor color, float width) => new()
    {
        Color = color, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = width,
        StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round,
    };

    private static float Ease(float x)
    {
        x = Math.Clamp(x, 0, 1);
        return x * x * (3 - 2 * x);
    }

    private static float Pulse(float x) => x is <= 0 or >= 1 ? 0 : MathF.Sin(x * MathF.PI);

    private static SKColor Mix(SKColor a, SKColor b, float f) => new(
        (byte)(a.Red + (b.Red - a.Red) * f), (byte)(a.Green + (b.Green - a.Green) * f), (byte)(a.Blue + (b.Blue - a.Blue) * f));

    public void Dispose()
    {
        foreach (var (path, _, _) in _veins) path.Dispose();
        _plot.Dispose();
    }
}
