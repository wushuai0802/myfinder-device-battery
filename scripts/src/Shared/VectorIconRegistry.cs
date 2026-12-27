using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;

// Shared zero-DLL UI foundation (v2.3), C# 5 only. See ThemeTokens6.cs for the compile contract.
namespace MyFinder.SharedUi {
    internal enum IconCategory { Ui = 0, Hardware = 1, Rail = 2, System = 3 }

    // Outline: every stroke shape is stroked only. Duotone: "duo" shapes also get an 18% fill.
    internal enum IconRenderMode { Outline = 0, Duotone = 1 }

    // The 60-icon D1 library (D1-Vector-Icon-Library-Studio.html): 20x20 optical grid, safe area
    // [2..18], stroke 1.55 with round caps/joins, Outline + 18% Duotone. Pure vector, no font/emoji
    // fallback. Shapes were normalised from the frozen SVG (arcs -> cubic Beziers, relative ->
    // absolute) into: 's' stroke | 'd' duo (stroke + duotone fill) | 'f' solid fill, followed by
    // M/L/C/Z path ops, "O cx cy r" circles or "R x y w h rx" rounded rectangles.
    internal static class VectorIconRegistry {
        internal const float GridSize = 20f;
        internal const float StrokeWidth = 1.55f;
        internal const float DuotoneOpacity = 0.18f;
        internal const int ExpectedCount = 60;

        sealed class IconShape {
            internal char Kind;
            internal char[] Ops;
            internal float[] Args;
        }

        sealed class IconDefinition {
            internal string Id;
            internal IconCategory Category;
            internal IconShape[] Shapes;
        }

        static readonly List<IconDefinition> Ordered = new List<IconDefinition>();
        static readonly Dictionary<string, IconDefinition> Map = new Dictionary<string, IconDefinition>(StringComparer.Ordinal);

        static VectorIconRegistry() {
            I("sun", IconCategory.Ui, "d O 10 10 3.6", "s M 10 2.4 L 10 4.4 M 10 15.6 L 10 17.6 M 2.4 10 L 4.4 10 M 15.6 10 L 17.6 10 M 4.6 4.6 L 6 6 M 14 14 L 15.4 15.4 M 15.4 4.6 L 14 6 M 6 14 L 4.6 15.4");
            I("moon", IconCategory.Ui, "d M 15.9 11.9 C 15.003 14.692 12.272 16.473 9.356 16.169 C 6.439 15.866 4.134 13.561 3.831 10.644 C 3.527 7.728 5.308 4.997 8.1 4.1 C 5.946 6.254 5.946 9.746 8.1 11.9 C 10.254 14.054 13.746 14.054 15.9 11.9 Z");
            I("theme-auto", IconCategory.Ui, "s O 10 10 6.8", "d M 10 3.2 C 13.756 3.2 16.8 6.244 16.8 10 C 16.8 13.756 13.756 16.8 10 16.8 Z");
            I("search", IconCategory.Ui, "d O 9 9 5.5", "s M 13.2 13.2 L 17.4 17.4");
            I("close", IconCategory.Ui, "s M 4.8 4.8 L 15.2 15.2 M 15.2 4.8 L 4.8 15.2");
            I("refresh", IconCategory.Ui, "s M 15.8 7.6 C 14.478 4.855 11.381 3.45 8.445 4.262 C 5.509 5.074 3.574 7.871 3.85 10.905 C 4.126 13.938 6.533 16.34 9.568 16.61 C 12.602 16.879 15.394 14.938 16.2 12", "s M 16.2 3.6 L 16.2 7.6 L 12.2 7.6");
            I("copy", IconCategory.Ui, "d R 7 6.2 9.8 10.8 2", "s M 12.6 6.2 L 12.6 4.8 C 12.6 3.806 11.794 3 10.8 3 L 5 3 C 4.006 3 3.2 3.806 3.2 4.8 L 3.2 12.4 C 3.2 13.394 4.006 14.2 5 14.2 L 7 14.2");
            I("check", IconCategory.Ui, "s M 3.5 10.4 L 7.9 14.8 L 16.6 5.6");
            I("check-circle", IconCategory.Ui, "d O 10 10 7.2", "s M 6.8 10.2 L 9.1 12.6 L 13.5 7.8");
            I("alert-circle", IconCategory.Ui, "d O 10 10 7.2", "s M 10 6.2 L 10 10.8", "f O 10 13.8 0.95");
            I("info-circle", IconCategory.Ui, "d O 10 10 7.2", "s M 10 9.2 L 10 13.6", "f O 10 6.4 0.95");
            I("eye", IconCategory.Ui, "d M 2.2 10 C 4.2 6.2 7 4.4 10 4.4 C 13 4.4 15.8 6.2 17.8 10 C 15.8 13.8 13 15.6 10 15.6 C 7 15.6 4.2 13.8 2.2 10 Z", "s O 10 10 2.4");
            I("eye-off", IconCategory.Ui, "s M 3.2 3.2 L 16.8 16.8", "s M 8.6 4.6 C 12.594 3.794 16.556 6.12 17.8 10 C 17.194 11.226 16.343 12.316 15.3 13.2 M 5.5 6.3 C 4.107 7.237 2.972 8.509 2.2 10 C 4.2 13.8 7 15.6 10 15.6 C 11.4 15.6 12.7 15.2 14 14.4", "s M 8.3 8.4 C 7.721 9.346 7.865 10.566 8.65 11.35 C 9.434 12.135 10.654 12.279 11.6 11.7");
            I("pin", IconCategory.Ui, "d M 7 3.4 L 13 3.4 L 12 8.2 L 14.6 11 L 5.4 11 L 8 8.2 Z", "s M 10 11 L 10 17.4");
            I("pin-filled", IconCategory.Ui, "f M 6.8 3.2 L 13.2 3.2 L 12.1 8.2 L 14.8 11.2 L 5.2 11.2 L 7.9 8.2 Z", "s M 10 11.2 L 10 17.4");
            I("plus", IconCategory.Ui, "s M 10 4 L 10 16 M 4 10 L 16 10");
            I("more", IconCategory.Ui, "f O 4.8 10 1.25", "f O 10 10 1.25", "f O 15.2 10 1.25");
            I("grip", IconCategory.Ui, "f O 7.4 5.2 1.15", "f O 12.6 5.2 1.15", "f O 7.4 10 1.15", "f O 12.6 10 1.15", "f O 7.4 14.8 1.15", "f O 12.6 14.8 1.15");
            I("lock", IconCategory.Ui, "d R 4 8.8 12 8.2 2.2", "s M 6.8 8.8 L 6.8 6.4 C 6.8 4.633 8.233 3.2 10 3.2 C 11.767 3.2 13.2 4.633 13.2 6.4 L 13.2 8.8", "f O 10 12.8 1");
            I("unlock", IconCategory.Ui, "d R 4 8.8 12 8.2 2.2", "s M 6.8 8.8 L 6.8 6.2 C 6.808 4.78 7.75 3.536 9.114 3.143 C 10.478 2.75 11.938 3.302 12.7 4.5");
            I("mouse", IconCategory.Hardware, "d R 5 2.4 10 15.2 5", "s M 10 5.6 L 10 8.6");
            I("keyboard", IconCategory.Hardware, "d R 2.2 4.8 15.6 10.4 2", "s M 5.8 12.2 L 14.2 12.2", "f O 5.8 8.2 0.8", "f O 8.6 8.2 0.8", "f O 11.4 8.2 0.8", "f O 14.2 8.2 0.8");
            I("headset", IconCategory.Hardware, "s M 3.2 10.6 L 3.2 9.2 C 3.2 5.444 6.244 2.4 10 2.4 C 13.756 2.4 16.8 5.444 16.8 9.2 L 16.8 10.6", "d R 2.6 10.4 3.4 6 1.4", "d R 14 10.4 3.4 6 1.4");
            I("earbuds", IconCategory.Hardware, "d R 3.2 3.8 5 5.6 2.4", "s M 6.6 9.4 L 6.6 16.2", "d R 11.8 3.8 5 5.6 2.4", "s M 13.4 9.4 L 13.4 16.2");
            I("gamepad", IconCategory.Hardware, "d R 2.2 5 15.6 10 5", "s M 5.4 10 L 8.6 10 M 7 8.4 L 7 11.6", "f O 13.2 8.8 0.95", "f O 11.6 11.2 0.95");
            I("speaker", IconCategory.Hardware, "d M 2.8 7.5 L 6.2 7.5 L 10.6 3.8 L 10.6 16.2 L 6.2 12.5 L 2.8 12.5 Z", "s M 13.3 7.2 C 14.726 8.794 14.726 11.206 13.3 12.8 M 15.4 5 C 18.092 7.79 18.092 12.21 15.4 15");
            I("speaker-off", IconCategory.Hardware, "d M 2.8 7.5 L 6.2 7.5 L 10.6 3.8 L 10.6 16.2 L 6.2 12.5 L 2.8 12.5 Z", "s M 13.4 7.6 L 17.4 12.4 M 17.4 7.6 L 13.4 12.4");
            I("mic", IconCategory.Hardware, "d R 7.2 2.4 5.6 9.2 2.8", "s M 4.6 9.6 C 4.6 12.582 7.018 15 10 15 C 12.982 15 15.4 12.582 15.4 9.6 M 10 15 L 10 17.6 M 7 17.6 L 13 17.6");
            I("mic-off", IconCategory.Hardware, "d R 7.2 2.4 5.6 9.2 2.8", "s M 4.6 9.6 C 4.613 11.748 5.898 13.684 7.873 14.53 C 9.847 15.376 12.135 14.972 13.7 13.5 M 10 15 L 10 17.6 M 7 17.6 L 13 17.6 M 3.2 3.2 L 16.8 16.8");
            I("output-switch", IconCategory.Hardware, "s M 4.4 7 L 15.6 7 M 12.6 4 L 15.6 7 L 12.6 10 M 15.6 13 L 4.4 13 M 7.4 10 L 4.4 13 L 7.4 16");
            I("phone", IconCategory.Hardware, "d R 5.4 2.2 9.2 15.6 2", "s M 8.6 14.8 L 11.4 14.8");
            I("bolt", IconCategory.Hardware, "d M 11.3 2.2 L 4.6 10.8 L 9.4 10.8 L 8.4 17.8 L 15.2 9.2 L 10.4 9.2 Z");
            I("power", IconCategory.Hardware, "s M 6 5.2 C 3.879 6.898 3.061 9.751 3.961 12.316 C 4.861 14.88 7.282 16.596 10 16.596 C 12.718 16.596 15.139 14.88 16.039 12.316 C 16.939 9.751 16.121 6.898 14 5.2 M 10 2.4 L 10 9");
            I("dongle-24g", IconCategory.Hardware, "d R 6.8 3.2 6.4 9.4 1.6", "s M 8.2 12.6 L 8.2 17.2 L 11.8 17.2 L 11.8 12.6 M 4.2 6.8 C 3.032 8.034 3.032 9.966 4.2 11.2 M 15.8 6.8 C 16.968 8.034 16.968 9.966 15.8 11.2");
            I("bluetooth", IconCategory.Hardware, "d M 6.4 6.6 L 13.8 13.4 L 10 17 L 10 3 L 13.8 6.6 L 6.4 13.4");
            I("usb-c", IconCategory.Hardware, "d R 2.8 6.8 14.4 6.4 3.2", "s M 6.8 10 L 13.2 10");
            I("battery-ok", IconCategory.Hardware, "d R 2.4 6 13.4 8 1.8", "s M 17.4 8.4 L 17.4 11.6 M 5.4 8.8 L 12.8 8.8 L 12.8 11.2 L 5.4 11.2 Z");
            I("battery-low", IconCategory.Hardware, "d R 2.4 6 13.4 8 1.8", "s M 17.4 8.4 L 17.4 11.6 M 5.4 8.6 L 5.4 11.4");
            I("rail-devices", IconCategory.Rail, "d R 2.4 3 15.2 10.4 2", "s M 10 13.4 L 10 17 M 6.4 17 L 13.6 17");
            I("rail-scenes", IconCategory.Rail, "d M 11.2 2.4 L 5 10.6 L 9.6 10.6 L 8.6 17.6 L 15 9.4 L 10.4 9.4 Z");
            I("rail-studio", IconCategory.Rail, "d R 2.6 3 14.8 14 2.2", "s M 5.6 13.2 L 9 9.4 L 11.8 12 L 14.6 8.6", "f O 6.8 6.8 1.2");
            I("rail-look", IconCategory.Rail, "d O 10 10 7.2", "f O 6.8 8.4 1.2", "f O 10.4 6.2 1.2", "f O 13.4 9.4 1.2");
            I("rail-place", IconCategory.Rail, "d R 2.4 3.2 15.2 13.6 2", "s M 2.4 12.6 L 17.6 12.6 M 11.4 14.8 L 15 14.8");
            I("rail-taskbar", IconCategory.Rail, "d R 2.4 3.2 15.2 13.6 2", "f R 4.6 12.2 10.8 2.6 1");
            I("rail-plugins", IconCategory.Rail, "d R 2.6 2.6 6.2 6.2 1.6", "d R 11.2 2.6 6.2 6.2 1.6", "d R 2.6 11.2 6.2 6.2 1.6", "d R 11.2 11.2 6.2 6.2 1.6");
            I("rail-remind", IconCategory.Rail, "d M 10 2.6 C 12.651 2.6 14.8 4.749 14.8 7.4 L 14.8 11.4 L 16.4 13.6 L 3.6 13.6 L 5.2 11.4 L 5.2 7.4 C 5.2 4.749 7.349 2.6 10 2.6 Z", "s M 8.2 16 C 8.461 16.772 9.185 17.292 10 17.292 C 10.815 17.292 11.539 16.772 11.8 16");
            I("rail-diagnostics", IconCategory.Rail, "s M 2.2 10.6 L 5.4 10.6 L 7.8 4.2 L 11.2 15.6 L 13.6 10.6 L 17.8 10.6");
            I("rail-settings", IconCategory.Rail, "d O 10 10 3", "s M 10 2.6 L 11.1 4.4 L 13.2 4.6 L 13.8 6.6 L 15.6 7.8 L 15.1 9.9 L 15.6 12 L 13.8 13.2 L 13.2 15.2 L 11.1 15.4 L 10 17.4 L 8.9 15.6 L 6.8 15.4 L 6.2 13.4 L 4.4 12.2 L 4.9 10.1 L 4.4 8 L 6.2 6.8 L 6.8 4.8 L 8.9 4.6 Z");
            I("monitor", IconCategory.System, "d R 2.2 3.2 15.6 10.4 1.8", "s M 10 13.6 L 10 17 M 6.6 17 L 13.4 17");
            I("gpu", IconCategory.System, "d R 2.2 5.2 15.6 8.6 1.6", "s O 6.6 9.5 2.2", "s O 13.4 9.5 2.2", "s M 5.4 15.8 L 11.8 15.8 M 13.2 15.8 L 15.2 15.8");
            I("cpu", IconCategory.System, "d R 5 5 10 10 1.6", "s R 7.8 7.8 4.4 4.4 0.8", "s M 7.6 2.4 L 7.6 5 M 12.4 2.4 L 12.4 5 M 7.6 15 L 7.6 17.6 M 12.4 15 L 12.4 17.6 M 2.4 7.6 L 5 7.6 M 2.4 12.4 L 5 12.4 M 15 7.6 L 17.6 7.6 M 15 12.4 L 17.6 12.4");
            I("pc-case", IconCategory.System, "d R 4.6 2.2 10.8 15.6 1.8", "s M 4.6 5.6 L 15.4 5.6", "s R 6.8 7.6 6.4 7 1", "f O 12.6 3.9 0.85");
            I("dock", IconCategory.System, "d R 2.2 6.8 15.6 6.4 2", "f O 5 10 0.9", "s M 8.4 10 L 10.4 10 M 11.8 10 L 13.8 10 M 15.2 10 L 16 10");
            I("lightbar", IconCategory.System, "s M 8 3.4 L 12 3.4 M 10 3.4 L 10 6.2", "d R 2.4 6.2 15.2 3 1.4", "s M 6.2 11.8 L 4.8 16.2 M 10 11.8 L 10 16.4 M 13.8 11.8 L 15.2 16.2");
            I("audio-interface", IconCategory.System, "d R 2.2 5.2 15.6 9.6 2", "s O 12.4 10 2.8", "s M 12.4 10 L 14 8.4 M 7.2 7.6 L 7.2 12.4", "f O 4.6 8.4 0.8", "f O 4.6 11.6 0.8");
            I("mixer", IconCategory.System, "s M 4.8 3.4 L 4.8 16.6 M 10 3.4 L 10 16.6 M 15.2 3.4 L 15.2 16.6", "f O 4.8 7.2 1.9", "f O 10 12.4 1.9", "f O 15.2 8.6 1.9");
            I("window", IconCategory.System, "d R 2.4 3.2 15.2 13.6 2.2", "s M 2.4 7.4 L 17.6 7.4", "s R 5.4 10.2 6.2 3.2 1.2");
            I("download", IconCategory.System, "s M 10 2.8 L 10 12.2 M 6.4 8.6 L 10 12.2 L 13.6 8.6", "s M 3.2 13.8 L 3.2 15.4 C 3.2 16.394 4.006 17.2 5 17.2 L 15 17.2 C 15.994 17.2 16.8 16.394 16.8 15.4 L 16.8 13.8");
            I("chevron-right", IconCategory.System, "s M 7.6 4.6 L 13 10 L 7.6 15.4");
            I("back", IconCategory.System, "s M 12.4 4.6 L 7 10 L 12.4 15.4");
        }

        static void I(string id, IconCategory category, params string[] shapes) {
            var def = new IconDefinition();
            def.Id = id;
            def.Category = category;
            def.Shapes = new IconShape[shapes.Length];
            for (int i = 0; i < shapes.Length; i++) def.Shapes[i] = Parse(shapes[i]);
            if (Map.ContainsKey(id)) throw new InvalidOperationException("Duplicate vector icon id: " + id);
            Map.Add(id, def);
            Ordered.Add(def);
        }

        static IconShape Parse(string spec) {
            string[] parts = spec.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var shape = new IconShape();
            shape.Kind = parts[0][0];
            var ops = new List<char>();
            var args = new List<float>();
            for (int i = 1; i < parts.Length; i++) {
                string p = parts[i];
                char c = p[0];
                if (char.IsLetter(c)) ops.Add(c);
                else args.Add(float.Parse(p, NumberStyles.Float, CultureInfo.InvariantCulture));
            }
            shape.Ops = ops.ToArray();
            shape.Args = args.ToArray();
            return shape;
        }

        internal static int Count { get { return Ordered.Count; } }

        internal static bool Contains(string id) { return id != null && Map.ContainsKey(id); }

        internal static IList<string> Ids {
            get {
                var ids = new List<string>(Ordered.Count);
                foreach (IconDefinition d in Ordered) ids.Add(d.Id);
                return ids.AsReadOnly();
            }
        }

        internal static IList<string> IdsIn(IconCategory category) {
            var ids = new List<string>();
            foreach (IconDefinition d in Ordered) if (d.Category == category) ids.Add(d.Id);
            return ids.AsReadOnly();
        }

        internal static IconCategory CategoryOf(string id) {
            IconDefinition def;
            if (id == null || !Map.TryGetValue(id, out def)) throw new ArgumentException("Unknown vector icon: " + id);
            return def.Category;
        }

        // Maps the app's device kind strings to the unified hardware icon; unknown kinds -> null.
        internal static string ForDeviceKind(string kind) {
            if (string.IsNullOrEmpty(kind)) return null;
            switch (kind.Trim().ToLowerInvariant()) {
                case "mouse": return "mouse";
                case "keyboard": return "keyboard";
                case "headset": case "headphones": return "headset";
                case "earbuds": case "tws": case "buds": return "earbuds";
                case "gamepad": case "controller": case "joystick": return "gamepad";
                case "speaker": case "speakers": return "speaker";
                case "mic": case "microphone": return "mic";
                case "phone": return "phone";
                case "dongle": case "receiver": return "dongle-24g";
                default: return null;
            }
        }

        static PointF Map20(float x, float y, float ox, float oy, float scale) {
            return new PointF(ox + x * scale, oy + y * scale);
        }

        static void AddShape(GraphicsPath path, IconShape shape, float ox, float oy, float scale) {
            float[] a = shape.Args;
            int ai = 0;
            PointF cur = PointF.Empty;
            PointF start = PointF.Empty;
            for (int i = 0; i < shape.Ops.Length; i++) {
                switch (shape.Ops[i]) {
                    case 'M':
                        path.StartFigure();
                        cur = Map20(a[ai], a[ai + 1], ox, oy, scale);
                        start = cur;
                        ai += 2;
                        break;
                    case 'L': {
                        PointF p = Map20(a[ai], a[ai + 1], ox, oy, scale);
                        path.AddLine(cur, p);
                        cur = p;
                        ai += 2;
                        break;
                    }
                    case 'C': {
                        PointF c1 = Map20(a[ai], a[ai + 1], ox, oy, scale);
                        PointF c2 = Map20(a[ai + 2], a[ai + 3], ox, oy, scale);
                        PointF p = Map20(a[ai + 4], a[ai + 5], ox, oy, scale);
                        path.AddBezier(cur, c1, c2, p);
                        cur = p;
                        ai += 6;
                        break;
                    }
                    case 'Z':
                        path.CloseFigure();
                        cur = start;
                        break;
                    case 'O': {
                        float r = a[ai + 2] * scale;
                        PointF c = Map20(a[ai], a[ai + 1], ox, oy, scale);
                        path.StartFigure();
                        path.AddEllipse(c.X - r, c.Y - r, r * 2f, r * 2f);
                        ai += 3;
                        break;
                    }
                    case 'R': {
                        PointF o = Map20(a[ai], a[ai + 1], ox, oy, scale);
                        AddRoundRect(path, o.X, o.Y, a[ai + 2] * scale, a[ai + 3] * scale, a[ai + 4] * scale);
                        ai += 5;
                        break;
                    }
                    default:
                        throw new InvalidOperationException("Unknown vector icon op: " + shape.Ops[i]);
                }
            }
        }

        static void AddRoundRect(GraphicsPath path, float x, float y, float w, float h, float r) {
            r = Math.Min(r, Math.Min(w, h) / 2f);
            path.StartFigure();
            if (r <= 0.01f) {
                path.AddRectangle(new RectangleF(x, y, w, h));
                return;
            }
            float d = r * 2f;
            path.AddArc(x, y, d, d, 180f, 90f);
            path.AddArc(x + w - d, y, d, d, 270f, 90f);
            path.AddArc(x + w - d, y + h - d, d, d, 0f, 90f);
            path.AddArc(x, y + h - d, d, d, 90f, 90f);
            path.CloseFigure();
        }

        static void Fit(RectangleF bounds, out float ox, out float oy, out float scale) {
            float size = Math.Min(bounds.Width, bounds.Height);
            scale = size / GridSize;
            ox = bounds.X + (bounds.Width - size) / 2f;
            oy = bounds.Y + (bounds.Height - size) / 2f;
        }

        internal static int DuotoneAlpha(int alpha) {
            return Math.Max(0, Math.Min(255, (int)Math.Round(alpha * DuotoneOpacity)));
        }

        // Draws the icon centred in bounds (uniform scale, square). Returns false for unknown ids,
        // empty bounds or a fully transparent colour. Every GDI+ object is disposed before returning.
        internal static bool Draw(Graphics g, string id, RectangleF bounds, Color color, IconRenderMode mode) {
            if (g == null || id == null) return false;
            IconDefinition def;
            if (!Map.TryGetValue(id, out def)) return false;
            if (bounds.Width <= 0f || bounds.Height <= 0f || color.A == 0) return false;
            float ox, oy, scale;
            Fit(bounds, out ox, out oy, out scale);
            GraphicsState state = g.Save();
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                using (var pen = new Pen(color, StrokeWidth * scale))
                using (var solid = new SolidBrush(color))
                using (var duo = new SolidBrush(Color.FromArgb(DuotoneAlpha(color.A), color))) {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    pen.LineJoin = LineJoin.Round;
                    foreach (IconShape shape in def.Shapes) {
                        using (var path = new GraphicsPath(FillMode.Winding)) {
                            AddShape(path, shape, ox, oy, scale);
                            if (shape.Kind == 'f') {
                                g.FillPath(solid, path);
                            } else {
                                if (shape.Kind == 'd' && mode == IconRenderMode.Duotone) g.FillPath(duo, path);
                                g.DrawPath(pen, path);
                            }
                        }
                    }
                }
            } finally {
                g.Restore(state);
            }
            return true;
        }

        internal static bool Draw(Graphics g, string id, Rectangle bounds, Color color, IconRenderMode mode) {
            return Draw(g, id, new RectangleF(bounds.X, bounds.Y, bounds.Width, bounds.Height), color, mode);
        }

        // Renders into a new 32bpp ARGB bitmap (transparent background). Caller owns and disposes it.
        internal static Bitmap Render(string id, int sizePx, Color color, IconRenderMode mode) {
            if (!Contains(id)) throw new ArgumentException("Unknown vector icon: " + id);
            if (sizePx <= 0) throw new ArgumentOutOfRangeException("sizePx");
            var bmp = new Bitmap(sizePx, sizePx, PixelFormat.Format32bppPArgb);
            try {
                using (Graphics g = Graphics.FromImage(bmp)) {
                    g.Clear(Color.Transparent);
                    Draw(g, id, new RectangleF(0f, 0f, sizePx, sizePx), color, mode);
                }
                return bmp;
            } catch {
                bmp.Dispose();
                throw;
            }
        }

        // Union geometry of all shapes in target coordinates (hit testing / regions). Caller disposes.
        internal static GraphicsPath BuildPath(string id, RectangleF bounds) {
            IconDefinition def;
            if (id == null || !Map.TryGetValue(id, out def)) throw new ArgumentException("Unknown vector icon: " + id);
            float ox, oy, scale;
            Fit(bounds, out ox, out oy, out scale);
            var path = new GraphicsPath(FillMode.Winding);
            try {
                foreach (IconShape shape in def.Shapes) AddShape(path, shape, ox, oy, scale);
                return path;
            } catch {
                path.Dispose();
                throw;
            }
        }
    }
}
