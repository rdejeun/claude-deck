using SkiaSharp;

namespace ClaudeDeck.Core.Rendering;

/// <summary>
/// Animation de démarrage (1,9 s) dessinée sur les six touches comme sur une seule image, bords physiques compris.
/// Un signal de monitoring traverse le deck et devient l'arc d'horizon qui relie trois matières (nervures bleues en
/// réseau, aube, écailles vert et or) ; une étoile s'y lève, puis chaque touche fond vers son affichage normal.
/// Tout est calculé à partir du temps écoulé : si la liaison USB est lente, des images sautent sans ralentir l'animation.
/// </summary>
public sealed class StartupAnimation : IDisposable
{
    public const int DurationMs = 1900;
    /// <summary>Début du fondu vers l'affichage normal.</summary>
    public const int HandoverMs = 1480;

    private const int Key = 80, Gap = 24, Pitch = Key + Gap, Columns = 3, Keys = 6;
    internal const int Width = Columns * Key + 2 * Gap, Height = 2 * Key + Gap;

    // Arc d'horizon : sommet dans la touche du haut au centre, visible sur les trois touches du haut.
    private const float Peak = 50f, Sag = 24f, Mid = Width / 2f;
    private const float Radius = (Mid * Mid + Sag * Sag) / (2 * Sag);

    private static readonly SKColor Ink = new(0x14, 0x14, 0x13), Ivory = new(0xFA, 0xF9, 0xF5), Clay = new(0xE2, 0x7B, 0x55);

    private readonly List<(SKPath Path, float Start, float Width)> _veins = [];
    private readonly List<(SKPoint At, float Start)> _nodes = [];
    private readonly List<(SKPoint At, float Size, float Start, bool Warm)> _lights = [];
    private readonly List<(SKPoint At, byte Alpha)> _grain = [];

    public StartupAnimation()
    {
        var rnd = new Random(56);
        BuildVeins(rnd);
        for (var i = 0; i < 26; i++)
        {
            var x = Pitch + 4 + (float)rnd.NextDouble() * 72;
            var y = Pitch + 4 + (float)rnd.NextDouble() * 70;
            _lights.Add((new SKPoint(x, y), .9f + (float)rnd.NextDouble() * 1.3f, (float)rnd.NextDouble(), rnd.Next(4) != 0));
        }
        for (var i = 0; i < 260; i++)
            _grain.Add((new SKPoint((float)rnd.NextDouble() * Width, (float)rnd.NextDouble() * Height), (byte)rnd.Next(10, 38)));
    }

    /// <summary>Hauteur de l'horizon à l'abscisse x.</summary>
    private static float Horizon(float x) => Peak + Radius - MathF.Sqrt(Radius * Radius - (x - Mid) * (x - Mid));

    /// <param name="ms">Temps écoulé depuis le début.</param>
    /// <param name="live">Affichage normal des six touches, pour le fondu final ; null avant <see cref="HandoverMs"/>.</param>
    public KeyImage[] Render(double ms, IReadOnlyList<KeyImage>? live = null)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var c = new SKCanvas(bitmap)) Draw(c, (float)ms);

        var pixels = bitmap.Bytes;
        var images = new KeyImage[Keys];
        for (var k = 0; k < Keys; k++)
        {
            var (col, row) = (k % Columns, k / Columns);
            var rgba = new byte[Key * Key * 4];
            for (var y = 0; y < Key; y++)
                Buffer.BlockCopy(pixels, ((row * Pitch + y) * Width + col * Pitch) * 4, rgba, y * Key * 4, Key * 4);

            // Fondu du centre vers les bords.
            var fade = Ease((float)(ms - HandoverMs - Math.Abs(col - 1) * 70 - row * 50) / 230f);
            if (fade > 0 && live is not null && live[k].Size == Key)
            {
                var target = live[k].Rgba;
                for (var i = 0; i < rgba.Length; i++) rgba[i] = (byte)MathF.Round(rgba[i] + (target[i] - rgba[i]) * fade);
            }
            images[k] = new KeyImage(Key, rgba);
        }
        return images;
    }

    private void Draw(SKCanvas c, float t)
    {
        c.Clear(Ink);
        // Les matières se déploient de part et d'autre de l'horizon, le centre d'abord.
        DrawPanel(c, 1, Ease((t - 430) / 480), () => DrawDawn(c, t));
        DrawPanel(c, 0, Ease((t - 560) / 480), () => DrawLeaf(c, t));
        DrawPanel(c, 2, Ease((t - 640) / 480), () => DrawScales(c, t));
        DrawStar(c, t);
        DrawSignal(c, t);
    }

    private static void DrawPanel(SKCanvas c, int column, float open, Action draw)
    {
        if (open <= 0) return;
        c.Save();
        var x = column * Pitch - Gap / 2f;
        c.ClipRect(new SKRect(x, Peak + Sag / 2 - open * 80, x + Pitch, Peak + Sag / 2 + open * 126));
        draw();
        c.Restore();
    }

    private static SKPath Ground(int column)
    {
        var x0 = column * Pitch - Gap / 2f;
        var path = new SKPath();
        path.MoveTo(x0, Height);
        for (var x = x0; x <= x0 + Pitch; x += 4) path.LineTo(x, Horizon(Math.Clamp(x, 0, Width)));
        path.LineTo(x0 + Pitch, Height);
        path.Close();
        return path;
    }

    // ───── Centre : aube au-dessus d'une planète, dont les lumières s'allument une à une ─────

    private void DrawDawn(SKCanvas c, float t)
    {
        var x0 = Pitch - Gap / 2f;
        var day = .55f + .45f * Ease((t - 600) / 800);
        using (var sky = new SKPaint { IsAntialias = true })
        {
            sky.Shader = SKShader.CreateRadialGradient(new SKPoint(Mid, Peak + Radius), Radius + 62,
                [new(0xD8, 0x4A, 0x1E), new(0xF0, 0x8A, 0x4E), new(0xB9, 0x9B, 0xC0), new(0x5B, 0x8F, 0xCB), new(0x1B, 0x42, 0x78), new(0x08, 0x10, 0x20)],
                [Radius / (Radius + 62), (Radius + 6) / (Radius + 62), (Radius + 15) / (Radius + 62), (Radius + 28) / (Radius + 62), (Radius + 45) / (Radius + 62), 1f],
                SKShaderTileMode.Clamp);
            c.DrawRect(x0, 0, Pitch, Height, sky);
        }
        using (var night = new SKPaint { Color = Ink.WithAlpha((byte)(255 * (1 - day))) }) c.DrawRect(x0, 0, Pitch, Height, night);
        using (var ground = Ground(1))
        using (var p = new SKPaint { Color = new SKColor(0x0C, 0x0A, 0x0A), IsAntialias = true })
            c.DrawPath(ground, p);

        foreach (var (at, size, start, warm) in _lights)
        {
            var on = Ease((t - 800 - start * 550) / 120);
            if (on <= 0) continue;
            using var halo = new SKPaint { Color = (warm ? Clay : Ivory).WithAlpha((byte)(70 * on)), IsAntialias = true };
            c.DrawCircle(at, size * 2.6f, halo);
            using var dot = new SKPaint { Color = (warm ? new SKColor(0xFF, 0xA8, 0x7A) : Ivory).WithAlpha((byte)(255 * on)), IsAntialias = true };
            c.DrawCircle(at, size, dot);
        }
    }

    // ───── Gauche : nervures blanches sur cyanotype, qui poussent comme un réseau de neurones ─────

    private void BuildVeins(Random rnd)
    {
        SKPath Curve(SKPoint a, SKPoint b, float bend)
        {
            var p = new SKPath();
            p.MoveTo(a);
            var n = new SKPoint(-(b.Y - a.Y), b.X - a.X);
            p.QuadTo((a.X + b.X) / 2 + n.X * bend, (a.Y + b.Y) / 2 + n.Y * bend, b.X, b.Y);
            return p;
        }

        // Trois nervures maîtresses descendent de l'horizon ; chacune se ramifie deux fois.
        (SKPoint A, SKPoint B)[] mains = [(new(-8, 82), new(60, 190)), (new(28, 68), new(96, 160)), (new(66, 60), new(98, 104))];
        foreach (var (a, b) in mains)
        {
            _veins.Add((Curve(a, b, .08f), 0f, 2.4f));
            for (var i = 1; i <= 5; i++)
            {
                var f = i / 6f;
                var from = new SKPoint(a.X + (b.X - a.X) * f, a.Y + (b.Y - a.Y) * f);
                _nodes.Add((from, f * .5f));
                foreach (var side in new[] { -1, 1 })
                {
                    var angle = MathF.Atan2(b.Y - a.Y, b.X - a.X) + side * (.75f + (float)rnd.NextDouble() * .35f);
                    var len = 24 + (float)rnd.NextDouble() * 14;
                    var to = new SKPoint(from.X + MathF.Cos(angle) * len, from.Y + MathF.Sin(angle) * len);
                    _veins.Add((Curve(from, to, side * .12f), f * .45f, 1.3f));
                    _nodes.Add((to, f * .45f + .35f));
                    for (var j = 1; j <= 2; j++)
                    {
                        var g = j / 3f;
                        var mid = new SKPoint(from.X + (to.X - from.X) * g, from.Y + (to.Y - from.Y) * g);
                        var a2 = angle + (j == 1 ? 1 : -1) * 1f;
                        _veins.Add((Curve(mid, new SKPoint(mid.X + MathF.Cos(a2) * 13, mid.Y + MathF.Sin(a2) * 13), .1f), f * .45f + .25f, .8f));
                    }
                }
            }
        }
    }

    private void DrawLeaf(SKCanvas c, float t)
    {
        using (var paper = new SKPaint { Color = new SKColor(0x0C, 0x46, 0x7C) }) c.DrawRect(-Gap, 0, Pitch + Gap, Height, paper);
        DrawGrain(c, 0, Ivory);
        using var ground = Ground(0);
        using (var p = new SKPaint { Color = new SKColor(0x10, 0x5E, 0x9E), IsAntialias = true }) c.DrawPath(ground, p);
        c.Save();
        c.ClipPath(ground, antialias: true);
        var grow = Math.Clamp((t - 620) / 760, 0, 1);
        foreach (var (path, start, width) in _veins)
        {
            var part = Ease((grow - start) / .4f);
            if (part <= 0) continue;
            using var measure = new SKPathMeasure(path);
            using var shown = new SKPath();
            measure.GetSegment(0, measure.Length * part, shown, true);
            using var line = Stroke(Ivory.WithAlpha((byte)(width > 1 ? 245 : 170)), width);
            c.DrawPath(shown, line);
        }
        foreach (var (at, start) in _nodes)
        {
            // Chaque nœud s'éclaire au passage de la croissance.
            var pulse = Pulse((grow - start - .1f) / .5f);
            if (pulse <= 0) continue;
            using var dot = new SKPaint { Color = Ivory.WithAlpha((byte)(255 * pulse)), IsAntialias = true };
            c.DrawCircle(at, 1.2f + 1.8f * pulse, dot);
        }
        c.Restore();
    }

    // ───── Droite : écailles vert et or, balayées par un reflet ─────

    private void DrawScales(SKCanvas c, float t)
    {
        var x0 = 2 * Pitch - Gap / 2f;
        using (var dark = new SKPaint { Color = new SKColor(0x0B, 0x1C, 0x0E) }) c.DrawRect(x0, 0, Pitch, Height, dark);
        DrawGrain(c, 2, new SKColor(0x9C, 0xC2, 0x8A));
        using var ground = Ground(2);
        using (var p = new SKPaint { Color = new SKColor(0x10, 0x2A, 0x12), IsAntialias = true }) c.DrawPath(ground, p);
        c.Save();
        c.ClipPath(ground, antialias: true);
        var sweep = -20 + 170 * Math.Clamp((t - 700) / 800, 0, 1);
        using var scale = new SKPaint { IsAntialias = true };
        for (var ring = 0; ring < 16; ring++)
        {
            var r = Radius - 5 - ring * 8.5f;
            for (var i = -2; i < 14; i++)
            {
                // Rangées concentriques à l'horizon, en quinconce.
                var x = x0 + (i + (ring % 2) * .5f) * 9f;
                var dx = x - Mid;
                var y = Peak + Radius - MathF.Sqrt(r * r - dx * dx);
                var along = x - x0 + ring * 4f;
                var light = MathF.Exp(-MathF.Pow((along - sweep) / 26f, 2));
                var vary = .5f + .5f * MathF.Sin(ring * 1.7f + i * 2.3f);
                scale.Color = Mix(Mix(new SKColor(0x1F, 0x5A, 0x24), new SKColor(0x8E, 0x8A, 0x1E), vary), new SKColor(0xFF, 0xE0, 0x7A), light);
                c.DrawOval(x, y, 3.7f, 3.1f, scale);
            }
        }
        c.Restore();
    }

    private void DrawGrain(SKCanvas c, int column, SKColor color)
    {
        using var p = new SKPaint();
        foreach (var (at, alpha) in _grain)
        {
            if ((int)((at.X + Gap / 2f) / Pitch) != column) continue;
            p.Color = color.WithAlpha(alpha);
            c.DrawRect(at.X, at.Y, 1.2f, 1.2f, p);
        }
    }

    // ───── Étoile qui se lève ─────

    private static void DrawStar(SKCanvas c, float t)
    {
        var rise = Ease((t - 820) / 560);
        if (rise <= 0) return;
        c.Save();
        using (var ground = Ground(1)) c.ClipPath(ground, SKClipOperation.Difference, true);
        var y = Peak + 16 - 40 * rise;
        var r = 9 + 10 * rise;
        using (var glow = new SKPaint { IsAntialias = true })
        {
            glow.Shader = SKShader.CreateRadialGradient(new SKPoint(Mid, y), r * 2.1f,
                [new SKColor(0xFF, 0xE3, 0xC8, (byte)(170 * rise)), new SKColor(0xFF, 0xE3, 0xC8, 0)], SKShaderTileMode.Clamp);
            c.DrawCircle(Mid, y, r * 2.1f, glow);
        }
        using var ray = Stroke(new SKColor(0xFF, 0xF1, 0xE6), 3.6f);
        // Rayons inégaux, comme tracés à la main.
        ReadOnlySpan<float> lengths = [1f, .84f, .97f, .78f, 1f, .88f, .8f, 1f, .82f, .95f, .86f];
        for (var i = 0; i < lengths.Length; i++)
        {
            var a = (i * 360f / lengths.Length - 90f - 50f * (1 - rise) + 4f * MathF.Sin(i * 2.4f)) * MathF.PI / 180f;
            var len = r * 1.05f * lengths[i];
            c.DrawLine(Mid + MathF.Cos(a) * r * .16f, y + MathF.Sin(a) * r * .16f, Mid + MathF.Cos(a) * len, y + MathF.Sin(a) * len, ray);
        }
        c.Restore();
    }

    // ───── Signal de monitoring qui s'apaise en horizon ─────

    private static void DrawSignal(SKCanvas c, float t)
    {
        var head = -8 + (Width + 16) * Math.Clamp(t / 470, 0, 1);
        var beat = 1 - Ease((t - 400) / 260);
        using var path = new SKPath();
        for (var x = 0f; x <= Math.Min(head, Width); x += 1.5f)
        {
            var y = Horizon(x) + beat * Beat(x);
            if (x == 0) path.MoveTo(x, y); else path.LineTo(x, y);
        }
        var calm = 1 - beat;
        using (var glow = Stroke(Clay.WithAlpha((byte)(90 * beat + 30)), 7f)) c.DrawPath(path, glow);
        using (var line = Stroke(Mix(Clay, Ivory, calm), 2.6f - 1.2f * calm)) c.DrawPath(path, line);
        if (head < Width)
        {
            using var dot = new SKPaint { Color = Ivory, IsAntialias = true };
            c.DrawCircle(Math.Max(0, head), Horizon(Math.Clamp(head, 0, Width)) + beat * Beat(head), 3.6f, dot);
        }
    }

    /// <summary>Un battement au centre de chaque touche.</summary>
    private static float Beat(float x)
    {
        var d = (x - Key / 2f + 1.5f * Pitch) % Pitch - Pitch / 2f; // distance au centre de la touche la plus proche
        return -30 * MathF.Exp(-d * d / 14) + 12 * MathF.Exp(-(d - 8) * (d - 8) / 12) + 6 * MathF.Exp(-(d + 8) * (d + 8) / 14);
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
    }
}
