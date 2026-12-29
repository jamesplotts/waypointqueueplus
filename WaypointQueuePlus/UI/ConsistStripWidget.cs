using Model;
using Model.Ops;
using System;
using System.Collections.Generic;
using System.Linq;
using TMPro;
using UI;
using UI.Builder;
using UI.Tags;
using UnityEngine;
using UnityEngine.UI;
using WaypointQueue.Services;

namespace WaypointQueue.UI
{
    internal enum ConsistCarShape
    {
        Steam,
        Diesel,
        Tender,
        Box,
        Hopper,
        Tank,
        Flat,
        Gondola,
        Coach,
        Caboose,
        Other,
        Unknown
    }

    internal readonly struct StripCar
    {
        public StripCar(ConsistCarShape shape, Color color, bool added, bool leaving)
        {
            Shape = shape;
            Color = color;
            Added = added;
            Leaving = leaving;
        }

        public ConsistCarShape Shape { get; }
        public Color Color { get; }
        public bool Added { get; }
        public bool Leaving { get; }
        public bool IsEngine => Shape is ConsistCarShape.Steam or ConsistCarShape.Diesel or ConsistCarShape.Tender;
    }

    /// <summary>
    /// Renders a compact visual before -> after consist silhouette strip inside a waypoint card.
    /// Adapted from QbanRambo's Train Orders (ConsistStrip.cs — MIT License).
    /// </summary>
    internal sealed class ConsistStripWidget : MonoBehaviour
    {
        internal const float Height = 16f;

        private const float CarHeight = 12f;
        private const float CarWidth = 16f;
        private const float EngineWidth = 26f;
        private const float Gap = 2f;
        private const float ArrowWidth = 14f;
        private const float Underline = 2f;
        private const float CountFont = 11f;
        private const float CountCharWidth = 6.5f;
        private const float CountPadding = 6f;
        private const float MinScale = 0.55f;
        private const float LeavingAlpha = 0.3f;
        private const int MaxListed = 24;

        private static readonly Vector2 ArrowSize = new(7f, 12f);

        private static readonly Color EngineColor = new(206 / 255f, 186 / 255f, 148 / 255f);
        private static readonly Color NoDestinationColor = new(0.62f, 0.62f, 0.62f);
        private static readonly Color UnknownColor = new(0.55f, 0.55f, 0.55f);
        private static readonly Color AddedColor = new(1f, 0.75f, 0.38f);
        private static readonly Color ArrowColor = new(206 / 255f, 186 / 255f, 148 / 255f);
        private static readonly Color ProblemColor = new(1f, 0.42f, 0.32f);
        private static readonly Color CountColor = new(0.78f, 0.75f, 0.7f);

        private List<StripCar> _before = [];
        private List<StripCar> _after = [];
        private bool _problem;
        private float _builtWidth = -1f;

        internal static void AddToBuilder(UIPanelBuilder builder, ForecastResult result)
        {
            if (result == null) return;
            builder.HStack(line =>
            {
                line.Spacer(4f);
                RectTransform rect = line.Spacer();
                LayoutElement layout = rect.GetComponent<LayoutElement>();
                if (layout != null)
                {
                    layout.minHeight = Height;
                    layout.preferredHeight = Height;
                    layout.flexibleHeight = 0f;
                }
                Attach(rect, result);
                rect.Tooltip("Consist forecast", TooltipText(result));
                line.Spacer(4f);
            });
        }

        private static void Attach(RectTransform rect, ForecastResult result)
        {
            OpsController ops = OpsController.Shared;
            var strip = rect.gameObject.AddComponent<ConsistStripWidget>();
            strip._before = result.Before.Select(car => Describe(car, ops, false, result.Leaving.Contains(car.Id))).ToList();
            strip._after = result.After.Select(car => Describe(car, ops, result.Added.Contains(car.Id), false)).ToList();
            strip._problem = result.Problem;
            var hover = rect.gameObject.AddComponent<Image>();
            hover.color = new Color(0f, 0f, 0f, 0f);
            hover.raycastTarget = true;
        }

        internal static string TooltipText(ForecastResult result)
        {
            OpsController ops = OpsController.Shared;
            var lines = new List<string>();
            if (!string.IsNullOrEmpty(result.Note))
                lines.Add(result.Problem ? $"<color=#FF6A50>{result.Note}</color>" : result.Note);

            var added = result.After.Where(car => result.Added.Contains(car.Id)).ToList();
            if (added.Count > 0) lines.Add($"Couples {Count(added.Count)}");

            var leaving = result.Before.Where(car => result.Leaving.Contains(car.Id)).ToList();
            if (leaving.Count > 0)
            {
                lines.Add($"Leaves {Count(leaving.Count)} here:");
                lines.AddRange(leaving.Take(MaxListed).Select(car => Line(car, ops, false)));
                if (leaving.Count > MaxListed) lines.Add($"and {leaving.Count - MaxListed} more");
            }

            if (lines.Count > 0) lines.Add("");
            lines.Add($"Then, from the front ({Count(result.After.Count(car => car.IsCar))}):");
            lines.AddRange(result.After.Take(MaxListed).Select(car => Line(car, ops, result.Added.Contains(car.Id))));
            if (result.After.Count > MaxListed) lines.Add($"and {result.After.Count - MaxListed} more");
            if (result.Guess) lines.Add("<alpha=#99>Exact coupling/cut end is decided when the waypoint runs.");
            lines.Add("<alpha=#99>Forecast based on the current queue.");
            return string.Join("\n", lines);
        }

        private static string Count(int count) => count == 1 ? "1 car" : $"{count} cars";

        private static string Line(ForecastCar car, OpsController ops, bool added)
        {
            if (car.IsUnknown)
                return $"<color=#{Hex(UnknownColor)}>■</color> a standing car{(added ? " <color=#FFC060>new</color>" : "")}";

            var parts = new List<string> { car.Car.DisplayName };
            string model = car.Car.DefinitionInfo?.Metadata?.Name;
            if (!string.IsNullOrEmpty(model)) parts.Add(model);
            if (ops != null && ops.TryGetDestinationInfo(car.Car, out string destination, out bool arrived, out _, out _) && !string.IsNullOrEmpty(destination))
                parts.Add(arrived ? $"at {destination}" : $"to {destination}");

            Color color = Describe(car, ops, false, false).Color;
            return $"<color=#{Hex(color)}>■</color> {string.Join(", ", parts)}{(added ? " <color=#FFC060>new</color>" : "")}";
        }

        private static string Hex(Color color) => ColorUtility.ToHtmlStringRGB(color);

        private static StripCar Describe(ForecastCar car, OpsController ops, bool added, bool leaving)
        {
            if (car.IsUnknown) return new StripCar(ConsistCarShape.Unknown, UnknownColor, added, leaving);
            ConsistCarShape shape = ShapeFor(car.Car);
            Color color;
            if (shape is ConsistCarShape.Steam or ConsistCarShape.Diesel or ConsistCarShape.Tender)
            {
                color = EngineColor;
            }
            else if (ops != null && ops.TryGetDestinationInfo(car.Car, out _, out _, out _, out _))
            {
                Color tag = CarTagColor.For(car.Car, ops);
                color = new Color(tag.r, tag.g, tag.b, 1f);
            }
            else
            {
                color = NoDestinationColor;
            }
            return new StripCar(shape, color, added, leaving);
        }

        private static ConsistCarShape ShapeFor(Car car)
        {
            var type = car.CarType;
            string code = type.ToString();
            if (type.IsLocomotiveSteam) return ConsistCarShape.Steam;
            if (type.IsLocomotive || car is BaseLocomotive) return ConsistCarShape.Diesel;
            if (type.IsTender) return ConsistCarShape.Tender;
            if (type.IsCoach || type.IsBaggage) return ConsistCarShape.Coach;
            if (type.IsCaboose) return ConsistCarShape.Caboose;
            if (type.IsTank) return ConsistCarShape.Tank;
            if (type.IsFlat) return ConsistCarShape.Flat;
            if (type.IsGondola) return ConsistCarShape.Gondola;
            if (code.StartsWith("H", StringComparison.Ordinal)) return ConsistCarShape.Hopper;
            if (code.StartsWith("X", StringComparison.Ordinal) || code.StartsWith("R", StringComparison.Ordinal) || code.StartsWith("S", StringComparison.Ordinal)) return ConsistCarShape.Box;
            return ConsistCarShape.Other;
        }

        private void LateUpdate()
        {
            var rect = (RectTransform)transform;
            float width = rect.rect.width;
            if (width <= 1f || Mathf.Abs(width - _builtWidth) < 0.5f) return;
            _builtWidth = width;
            try
            {
                Rebuild(rect, width);
            }
            catch (Exception ex)
            {
                _builtWidth = float.MaxValue;
                ModLocator.Loader?.LogDebug($"ConsistStripWidget draw failed: {ex.Message}");
            }
        }

        private void Rebuild(RectTransform rect, float width)
        {
            for (int i = rect.childCount - 1; i >= 0; i--) Destroy(rect.GetChild(i).gameObject);
            TMP_Text font = FontSource();
            float side = (width - ArrowWidth) / 2f;
            Draw(rect, _before, 0f, side, font);
            Image arrow = NewImage(rect, "Arrow");
            arrow.sprite = ConsistSilhouettes.Arrow();
            arrow.color = _problem ? ProblemColor : ArrowColor;
            Place(arrow.rectTransform, side + (ArrowWidth - ArrowSize.x) / 2f, Underline + 1f, ArrowSize.x, ArrowSize.y);
            Draw(rect, _after, side + ArrowWidth, side, font);
        }

        private void Draw(RectTransform parent, List<StripCar> cars, float left, float width, TMP_Text font)
        {
            List<Token> tokens = Fit(cars, width, out float scale);
            float x = left;
            foreach (Token token in tokens)
            {
                if (token.Hidden > 0)
                {
                    string label = $"+{token.Hidden}";
                    TMP_Text text = CreateText(parent, font, label);
                    text.color = CountColor;
                    float cw = CountWidth(label);
                    Place(text.rectTransform, x, 0f, cw, Height);
                    x += cw + Gap;
                    continue;
                }
                StripCar car = cars[token.Index];
                float carWidth = WidthOf(car) * scale;
                Image image = NewImage(parent, "Car");
                image.sprite = ConsistSilhouettes.For(car.Shape);
                image.color = car.Leaving ? new Color(car.Color.r, car.Color.g, car.Color.b, LeavingAlpha) : car.Color;
                Place(image.rectTransform, x, Underline + 1f, carWidth, CarHeight);
                if (car.Added)
                {
                    Image line = NewImage(parent, "New");
                    line.color = AddedColor;
                    Place(line.rectTransform, x - Gap / 2f, 0f, carWidth + Gap, Underline);
                }
                x += carWidth + Gap * scale;
            }
        }

        private static List<Token> Fit(List<StripCar> cars, float width, out float scale)
        {
            scale = 1f;
            List<Token> all = Enumerable.Range(0, cars.Count).Select(Token.Car).ToList();
            if (Measure(cars, all) <= width) return all;

            for (int context = 2; context >= 0; context--)
            {
                List<Token> collapsed = Collapse(cars, context, false);
                if (Measure(cars, collapsed) <= width) return collapsed;
            }
            List<Token> tight = Collapse(cars, 0, true);
            float measured = Measure(cars, tight);
            if (measured > width && measured > 0f) scale = Mathf.Max(MinScale, width / measured);
            return tight;
        }

        private static List<Token> Collapse(List<StripCar> cars, int context, bool tight)
        {
            bool[] keep = new bool[cars.Count];
            for (int i = 0; i < cars.Count; i++)
            {
                StripCar car = cars[i];
                if (!car.IsEngine && !car.Added && !car.Leaving) continue;
                if (tight && !car.IsEngine && RunEdgeDistance(cars, i) >= 2) continue;
                for (int j = Mathf.Max(0, i - context); j <= Mathf.Min(cars.Count - 1, i + context); j++) keep[j] = true;
            }
            var tokens = new List<Token>();
            int hidden = 0;
            for (int i = 0; i < cars.Count; i++)
            {
                if (keep[i])
                {
                    if (hidden > 0) tokens.Add(Token.Gap(hidden));
                    hidden = 0;
                    tokens.Add(Token.Car(i));
                }
                else
                {
                    hidden++;
                }
            }
            if (hidden > 0) tokens.Add(Token.Gap(hidden));
            return tokens;
        }

        private static int RunEdgeDistance(List<StripCar> cars, int index)
        {
            bool Same(int i) => i >= 0 && i < cars.Count && cars[i].Added == cars[index].Added && cars[i].Leaving == cars[index].Leaving && !cars[i].IsEngine;
            int before = 0;
            while (Same(index - before - 1)) before++;
            int after = 0;
            while (Same(index + after + 1)) after++;
            return Mathf.Min(before, after);
        }

        private static float Measure(List<StripCar> cars, List<Token> tokens)
        {
            if (tokens.Count == 0) return 0f;
            float total = 0f;
            foreach (Token token in tokens)
                total += (token.Hidden > 0 ? CountWidth($"+{token.Hidden}") : WidthOf(cars[token.Index])) + Gap;
            return total - Gap;
        }

        private static float WidthOf(StripCar car) => car.Shape is ConsistCarShape.Steam or ConsistCarShape.Diesel ? EngineWidth : CarWidth;
        private static float CountWidth(string label) => label.Length * CountCharWidth + CountPadding;

        private TMP_Text FontSource()
        {
            Canvas canvas = GetComponentInParent<Canvas>();
            return canvas != null ? canvas.GetComponentsInChildren<TMP_Text>(true).FirstOrDefault(t => t.font != null) : null;
        }

        private static Image NewImage(RectTransform parent, string name)
        {
            var child = new GameObject(name, typeof(RectTransform));
            child.transform.SetParent(parent, false);
            var image = child.AddComponent<Image>();
            image.raycastTarget = false;
            return image;
        }

        private static TMP_Text CreateText(RectTransform parent, TMP_Text font, string value)
        {
            var child = new GameObject("Count", typeof(RectTransform));
            child.transform.SetParent(parent, false);
            var text = child.AddComponent<TextMeshProUGUI>();
            if (font != null)
            {
                text.font = font.font;
                text.fontSharedMaterial = font.fontSharedMaterial;
            }
            text.fontSize = CountFont;
            text.alignment = TextAlignmentOptions.Center;
            text.textWrappingMode = TextWrappingModes.NoWrap;
            text.overflowMode = TextOverflowModes.Overflow;
            text.raycastTarget = false;
            text.text = value;
            return text;
        }

        private static void Place(RectTransform rect, float x, float y, float width, float height)
        {
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.zero;
            rect.pivot = Vector2.zero;
            rect.anchoredPosition = new Vector2(x, y);
            rect.sizeDelta = new Vector2(width, height);
        }

        private readonly struct Token
        {
            private Token(int index, int hidden)
            {
                Index = index;
                Hidden = hidden;
            }
            public int Index { get; }
            public int Hidden { get; }
            public static Token Car(int index) => new(index, 0);
            public static Token Gap(int hidden) => new(-1, hidden);
        }
    }

    internal static class ConsistSilhouettes
    {
        private const int Scale = 4;
        private const int CarPixels = 13 * Scale;
        private const int EnginePixels = 22 * Scale;
        private const int HeightPixels = 10 * Scale;
        private const int Samples = 4;
        private const int ArrowPixels = 7 * Scale;
        private const int ArrowHeightPixels = 12 * Scale;

        private static readonly Dictionary<ConsistCarShape, Sprite> Sprites = [];
        private static Sprite _arrow;

        internal static Sprite For(ConsistCarShape shape)
        {
            if (Sprites.TryGetValue(shape, out Sprite sprite) && sprite != null) return sprite;
            sprite = Create(shape);
            Sprites[shape] = sprite;
            return sprite;
        }

        internal static Sprite Arrow()
        {
            if (_arrow != null) return _arrow;
            var fill = new List<Shape>
            {
                Shape.Polygon(new Vector2(3, 4), new Vector2(11, 4), new Vector2(25, 24), new Vector2(11, 44), new Vector2(3, 44), new Vector2(17, 24))
            };
            _arrow = Rasterize(ArrowPixels, ArrowHeightPixels, fill, []);
            return _arrow;
        }

        internal static void Reset()
        {
            foreach (Sprite sprite in Sprites.Values.Append(_arrow))
            {
                if (sprite == null) continue;
                UnityEngine.Object.Destroy(sprite.texture);
                UnityEngine.Object.Destroy(sprite);
            }
            Sprites.Clear();
            _arrow = null;
        }

        private static Sprite Create(ConsistCarShape shape)
        {
            int w = shape is ConsistCarShape.Steam or ConsistCarShape.Diesel ? EnginePixels : CarPixels;
            var fill = new List<Shape>();
            var cut = new List<Shape>();
            switch (shape)
            {
                case ConsistCarShape.Steam:
                    fill.Add(Shape.RoundRect(12, 14, 64, 30, 7));
                    fill.Add(Shape.Rect(4, 12, 15, 31));
                    fill.Add(Shape.Rect(11, 29, 18, 38));
                    fill.Add(Shape.Rect(34, 29, 42, 35));
                    fill.Add(Shape.Rect(62, 9, 84, 36));
                    fill.Add(Shape.Rect(60, 35, 86, 39));
                    fill.Add(Shape.Rect(2, 7, 86, 11));
                    fill.Add(Shape.Circle(22, 7, 6));
                    fill.Add(Shape.Circle(37, 7, 6));
                    fill.Add(Shape.Circle(52, 7, 6));
                    fill.Add(Shape.Circle(75, 5, 4));
                    break;
                case ConsistCarShape.Diesel:
                    fill.Add(Shape.Rect(2, 8, 86, 12));
                    fill.Add(Shape.Rect(4, 12, 15, 27));
                    fill.Add(Shape.Rect(14, 12, 33, 37));
                    fill.Add(Shape.Rect(32, 12, 84, 30));
                    fill.Add(Shape.Circle(14, 5, 4));
                    fill.Add(Shape.Circle(25, 5, 4));
                    fill.Add(Shape.Circle(63, 5, 4));
                    fill.Add(Shape.Circle(74, 5, 4));
                    cut.Add(Shape.Rect(18, 27, 29, 33));
                    break;
                case ConsistCarShape.Tender:
                    fill.Add(Shape.Rect(3, 9, w - 3, 28));
                    fill.Add(Shape.RoundRect(8, 26, w - 8, 33, 3));
                    Wheels(fill, w);
                    break;
                case ConsistCarShape.Box:
                    fill.Add(Shape.Rect(2, 9, w - 2, 37));
                    cut.Add(Shape.Rect(w / 2f - 1f, 13, w / 2f + 1f, 33));
                    Wheels(fill, w);
                    break;
                case ConsistCarShape.Hopper:
                    fill.Add(Shape.Polygon(new Vector2(2, 36), new Vector2(w - 2, 36), new Vector2(w - 2, 22), new Vector2(w / 2f + 7, 10), new Vector2(w / 2f - 7, 10), new Vector2(2, 22)));
                    Wheels(fill, w);
                    break;
                case ConsistCarShape.Tank:
                    fill.Add(Shape.Rect(3, 9, w - 3, 13));
                    fill.Add(Shape.RoundRect(2, 12, w - 2, 30, 9));
                    fill.Add(Shape.Rect(w / 2f - 5, 28, w / 2f + 5, 35));
                    Wheels(fill, w);
                    break;
                case ConsistCarShape.Flat:
                    fill.Add(Shape.Rect(1, 10, w - 1, 16));
                    Wheels(fill, w);
                    break;
                case ConsistCarShape.Gondola:
                    fill.Add(Shape.Rect(2, 9, w - 2, 24));
                    Wheels(fill, w);
                    break;
                case ConsistCarShape.Coach:
                    fill.Add(Shape.RoundRect(2, 9, w - 2, 37, 6));
                    for (float x = 8f; x + 5f < w - 6f; x += 9f) cut.Add(Shape.Rect(x, 24, x + 5f, 31));
                    Wheels(fill, w);
                    break;
                case ConsistCarShape.Caboose:
                    fill.Add(Shape.Rect(3, 9, w - 3, 30));
                    fill.Add(Shape.Rect(w / 2f - 9, 29, w / 2f + 9, 39));
                    Wheels(fill, w);
                    break;
                case ConsistCarShape.Unknown:
                    fill.Add(Shape.RoundRect(2, 9, w - 2, 37, 4));
                    cut.Add(Shape.RoundRect(6, 13, w - 6, 33, 2));
                    Wheels(fill, w);
                    break;
                default:
                    fill.Add(Shape.RoundRect(2, 9, w - 2, 34, 4));
                    Wheels(fill, w);
                    break;
            }
            return Rasterize(w, HeightPixels, fill, cut);
        }

        private static Sprite Rasterize(int width, int height, List<Shape> fill, List<Shape> cut)
        {
            var pixels = new Color32[width * height];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int covered = 0;
                    for (int sy = 0; sy < Samples; sy++)
                    {
                        for (int sx = 0; sx < Samples; sx++)
                        {
                            var point = new Vector2(x + (sx + 0.5f) / Samples, y + (sy + 0.5f) / Samples);
                            if (fill.Any(item => item.Contains(point)) && !cut.Any(item => item.Contains(point))) covered++;
                        }
                    }
                    pixels[y * width + x] = new Color32(255, 255, 255, (byte)(covered * 255 / (Samples * Samples)));
                }
            }
            var texture = new Texture2D(width, height, TextureFormat.RGBA32, true)
            {
                filterMode = FilterMode.Trilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.DontSave
            };
            texture.SetPixels32(pixels);
            texture.Apply(true);
            var sprite = Sprite.Create(texture, new Rect(0, 0, width, height), new Vector2(0.5f, 0.5f), 100f);
            sprite.hideFlags = HideFlags.DontSave;
            return sprite;
        }

        private static void Wheels(List<Shape> fill, float width)
        {
            fill.Add(Shape.Circle(9, 5, 4));
            fill.Add(Shape.Circle(width - 9, 5, 4));
        }

        private sealed class Shape(Func<Vector2, bool> contains)
        {
            public bool Contains(Vector2 point) => contains(point);
            public static Shape Rect(float left, float bottom, float right, float top) => new(p => p.x >= left && p.x <= right && p.y >= bottom && p.y <= top);
            public static Shape Circle(float x, float y, float radius) => new(p => (p - new Vector2(x, y)).sqrMagnitude <= radius * radius);
            public static Shape RoundRect(float left, float bottom, float right, float top, float radius) => new(p =>
            {
                float cx = Mathf.Clamp(p.x, left + radius, right - radius);
                float cy = Mathf.Clamp(p.y, bottom + radius, top - radius);
                return (p - new Vector2(cx, cy)).sqrMagnitude <= radius * radius;
            });
            public static Shape Polygon(params Vector2[] points) => new(p =>
            {
                bool inside = false;
                for (int i = 0, j = points.Length - 1; i < points.Length; j = i++)
                {
                    Vector2 a = points[i];
                    Vector2 b = points[j];
                    if ((a.y > p.y) != (b.y > p.y) && p.x < (b.x - a.x) * (p.y - a.y) / (b.y - a.y) + a.x) inside = !inside;
                }
                return inside;
            });
        }
    }
}
