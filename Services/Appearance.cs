using System;
using System.Collections.Generic;
using Microsoft.UI;            // Colors：WinUI 3 里它在 Microsoft.UI 下（不是 Windows.UI）
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace HensieyeQuant.Services
{
    /// <summary>
    /// 外观：强调色预设 + 界面字号缩放。
    ///
    /// ★ 两件事都改在**应用级资源**上（Application.Current.Resources）：
    ///   控件用的都是 {ThemeResource ...}，这类查找是运行时的 ——
    ///   所以改完立刻生效，不用重启、也不用重建页面。
    /// ★ 两条"只管界面、不碰表格"的保证：
    ///   · 表格用的是自己那套中性画刷（HyTable*），不含强调色；
    ///   · 表格字号由表格代码自己设定（MakeText / 缩放滑块），不走这些文字样式。
    /// </summary>
    internal static class Appearance
    {
        /// <summary>预设强调色：名字 → 基色。</summary>
        private static readonly (string Key, string Name, Color Base)[] Presets =
        {
            ("blue",   "蓝", Color.FromArgb(255, 0x0F, 0x6C, 0xBD)),
            ("green",  "绿", Color.FromArgb(255, 0x10, 0x7C, 0x41)),
            ("purple", "紫", Color.FromArgb(255, 0x6B, 0x3F, 0xA0)),
            ("orange", "橙", Color.FromArgb(255, 0xB8, 0x5A, 0x00)),
            ("red",    "红", Color.FromArgb(255, 0xB1, 0x0E, 0x1C)),
            ("teal",   "青", Color.FromArgb(255, 0x03, 0x84, 0x8C)),
        };

        /// <summary>字号缩放：名字 → 倍率（只作用于界面的几套文字样式）。</summary>
        private static readonly (string Key, string Name, double Factor)[] FontScales =
        {
            ("small",    "小",   0.9),
            ("standard", "标准", 1.0),
            ("large",    "大",   1.15),
            ("huge",     "超大", 1.3),
        };

        /// <summary>
        /// 界面上用到的那几套文字样式 → 它们在 Fluent 里的基准字号。
        /// ★ 只列界面用到的这几套；表格的字号完全不走样式，所以不会被放大。
        /// </summary>
        private static readonly (string StyleKey, double BaseSize)[] TextStyles =
        {
            ("CaptionTextBlockStyle", 12),
            ("BodyTextBlockStyle", 14),
            ("BodyStrongTextBlockStyle", 14),
            ("SubtitleTextBlockStyle", 20),
            ("TitleTextBlockStyle", 28),
        };

        internal static string NormalizeAccent(string? key) => Find(Presets, key, "blue").Key;

        internal static string NormalizeScale(string? key) => Find(FontScales, key, "standard").Key;

        /// <summary>按名字取预设；名字不认识就退回默认值。</summary>
        private static (string Key, string Name, Color Base) Find(
            (string Key, string Name, Color Base)[] table, string? key, string fallback)
        {
            foreach (var item in table)
            {
                if (string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase)) return item;
            }
            foreach (var item in table)
            {
                if (string.Equals(item.Key, fallback, StringComparison.OrdinalIgnoreCase)) return item;
            }
            return table[0];
        }

        private static (string Key, string Name, double Factor) Find(
            (string Key, string Name, double Factor)[] table, string? key, string fallback)
        {
            foreach (var item in table)
            {
                if (string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase)) return item;
            }
            foreach (var item in table)
            {
                if (string.Equals(item.Key, fallback, StringComparison.OrdinalIgnoreCase)) return item;
            }
            return table[0];
        }

        /// <summary>应用外观设置（启动时、以及用户在设置里改完时调用）。</summary>
        /// <param name="dark">当前**实际生效**的主题是不是深色（"跟随系统"时看系统）</param>
        internal static void Apply(string? accentKey, string? scaleKey, bool dark)
        {
            ApplyAccent(accentKey, dark);
            ApplyFontScale(scaleKey);
        }

        /// <summary>
        /// 强调色：把预设色写进系统那几支强调资源。
        /// ★ 只写强调族的键 —— 控件的按钮、开关、选中态会跟着变；
        ///   表格画刷一个都不在这串键里，所以表格配色不受影响。
        /// </summary>
        /// <param name="dark">当前实际生效的主题是不是深色（决定侧栏 / 按钮那套覆写要不要插旗）</param>
        private static void ApplyAccent(string? accentKey, bool dark)
        {
            var preset = Find(Presets, accentKey, "blue");
            var resources = Application.Current.Resources;

            resources["SystemAccentColor"] = preset.Base;
            resources["SystemAccentColorLight1"] = Mix(preset.Base, Colors.White, 0.15);
            resources["SystemAccentColorLight2"] = Mix(preset.Base, Colors.White, 0.30);
            resources["SystemAccentColorLight3"] = Mix(preset.Base, Colors.White, 0.45);
            resources["SystemAccentColorDark1"] = Mix(preset.Base, Colors.Black, 0.15);
            resources["SystemAccentColorDark2"] = Mix(preset.Base, Colors.Black, 0.30);
            resources["SystemAccentColorDark3"] = Mix(preset.Base, Colors.Black, 0.45);

            // ★ 这九支画刷走 Put（改颜色，不换对象）：
            //   它们就是开关、单选圆点、选中态真正用到的那几支。
            //   换对象的话，已经解析过的控件手里还攥着旧的那支 —— 只有重新解析才会变，
            //   表现就是"只有一部分控件变色，其余仍是旧色"（要悬停/切页才跟上来）。
            //   改同一支画刷的 Color 会直接通知所有使用者重绘，当场全变。
            Tint(resources, "AccentFillColorDefaultBrush", preset.Base);
            Tint(resources, "AccentFillColorSecondaryBrush", Mix(preset.Base, Colors.White, 0.10));
            Tint(resources, "AccentFillColorTertiaryBrush", Mix(preset.Base, Colors.White, 0.20));
            Tint(resources, "AccentFillColorDisabledBrush", Mix(preset.Base, Colors.White, 0.60));

            // ★★ 2026-12：强调色文字也要跟着深浅色主题走 —— 原来深浅两档都往黑色压暗，
            //   深色模式下超链接 / 强调文字落在深色背景上几乎看不见。
            //   浅色：压暗成深色；深色：提亮成浅色，保证两种模式下都清晰可读。
            Tint(resources, "AccentTextFillColorPrimaryBrush",
                dark ? Mix(preset.Base, Colors.White, 0.55) : Mix(preset.Base, Colors.Black, 0.25));
            Tint(resources, "AccentTextFillColorSecondaryBrush",
                dark ? Mix(preset.Base, Colors.White, 0.42) : Mix(preset.Base, Colors.Black, 0.10));
            Tint(resources, "AccentTextFillColorTertiaryBrush",
                dark ? Mix(preset.Base, Colors.White, 0.30) : preset.Base);

            Tint(resources, "TextOnAccentFillColorPrimaryBrush", Colors.White);
            Tint(resources, "TextOnAccentFillColorSecondaryBrush", Mix(Colors.White, preset.Base, 0.20));

            // ---- 左侧栏：**两种主题下都上强调色系** ----
            //
            // ★ 深浅两套配色（同一批键，只是颜色不同）：
            //     · 深色：底色压深一档 + 白字 —— 强调色在深底上最醒目；
            //     · 浅色：底色取强调色的浅调 + 深字 —— 保留"浅色＝浅底深字"的观感，
            //       同时一眼能看出色相跟着强调色走。
            // ★ 走 Tint（改现有画刷的颜色、不换对象）：切主题/切色时当场变，不用重建界面。
            var pane = dark
                ? Mix(preset.Base, Colors.Black, 0.35)
                : Mix(preset.Base, Colors.White, 0.86);

            var paneHover = dark
                ? Mix(preset.Base, Colors.White, 0.12)
                : Mix(preset.Base, Colors.White, 0.72);

            var paneFore = dark
                ? Colors.White
                : Mix(preset.Base, Colors.Black, 0.55);

            Tint(resources, "NavigationViewDefaultPaneBackground", pane);
            Tint(resources, "NavigationViewExpandedPaneBackground", pane);
            Tint(resources, "NavigationViewTopPaneBackground", pane);
            Tint(resources, "NavigationViewItemForeground", paneFore);
            Tint(resources, "NavigationViewItemForegroundPointerOver", paneFore);
            Tint(resources, "NavigationViewItemForegroundSelected", paneFore);
            Tint(resources, "NavigationViewItemBackgroundPointerOver", paneHover);

            // ---- 标准按钮：**只在深色模式下覆写** ----
            //
            // ★ 为什么浅色模式不能碰这组键（2026-10 踩过的坑）：
            //   ButtonForeground / ButtonBackground 是**所有标准按钮共用**的。
            //   而设置页那几张分类卡片、表格上方的工具条、托盘悬浮窗里的条目，
            //   都是**自己指定了底色**的按钮（浅色卡片底 / 透明底）——
            //   一旦把前景统一改成白色，它们就成了"浅底白字"：
            //   文字看不见，点一下（按下态底色才换成强调色）才显示出来。
            // ★ 所以浅色模式保持按钮中性：文字跟着系统走（浅色下就是深字），
            //   谁都能看清；侧栏与开关、单选圆点、超链接照旧是强调色。
            if (dark)
            {
                Own(resources, "ButtonBackground", preset.Base);
                Own(resources, "ButtonBackgroundPointerOver", Mix(preset.Base, Colors.White, 0.12));
                Own(resources, "ButtonBackgroundPressed", Mix(preset.Base, Colors.Black, 0.12));
                Own(resources, "ButtonForeground", Colors.White);
                Own(resources, "ButtonForegroundPointerOver", Colors.White);
                Own(resources, "ButtonForegroundPressed", Colors.White);
            }
            else
            {
                // 换回浅色：把上面那组键整组撤掉，交还给系统（中性底 + 系统字色）
                Drop(resources, ButtonKeys);
            }
        }

        /// <summary>
        /// 只覆写在深色模式下的那组按钮键。
        /// ★ 它们是"我们自己放进去的画刷"，所以浅色模式能整组撤掉；
        ///   强调族与侧栏那几支是系统那边本来就有的键（只改颜色），不能撤。
        /// </summary>
        private static readonly string[] ButtonKeys =
        {
            "ButtonBackground",
            "ButtonBackgroundPointerOver",
            "ButtonBackgroundPressed",
            "ButtonForeground",
            "ButtonForegroundPointerOver",
            "ButtonForegroundPressed",
        };

        /// <summary>
        /// 给**已经存在**的那支画刷改颜色（不换对象）。
        ///
        /// ★ 为什么必须"改颜色"而不是"换一支新的"：
        ///   控件解析 {ThemeResource ...} 时取到的是**那支画刷对象**，并把引用存下来。
        ///   换成新对象以后，已经显示出来的控件手里还攥着旧的那支 ——
        ///   只有重新解析一次才会变，表现就是"切了颜色要切页面（或悬停一下）才变"。
        ///   改同一支画刷的 Color 会直接通知所有使用者重绘，当场全变。
        ///
        /// ★ 用在强调族与左侧栏这几支上：它们本来就是系统字典里就有的键。
        /// </summary>
        private static void Tint(ResourceDictionary resources, string key, Color color)
        {
            try
            {
                if (resources.TryGetValue(key, out var existing) && existing is SolidColorBrush brush)
                {
                    brush.Color = color;
                    return;
                }
            }
            catch
            {
                // 取不到就往下走，走"新建"那条路
            }

            try
            {
                resources[key] = new SolidColorBrush(color);
            }
            catch
            {
                // 放不进去不影响其它键
            }
        }

        /// <summary>
        /// 放/改**我们自己那支**画刷（记进账本），这样浅色模式可以用 Drop 整组撤掉。
        ///
        /// ★ 与 Tint 的区别：Tint 可能改到系统那支（撤不掉，也不该撤）；
        ///   Own 保证这支是我们自己的 —— 撤掉以后系统原本的值自然回来。
        /// </summary>
        private static void Own(ResourceDictionary resources, string key, Color color)
        {
            try
            {
                if (_ownKeys.Contains(key)
                    && resources.TryGetValue(key, out var existing)
                    && existing is SolidColorBrush brush)
                {
                    brush.Color = color;
                    return;
                }
            }
            catch
            {
                // 取不到就当没放过，下面重新放
            }

            try
            {
                resources[key] = new SolidColorBrush(color);
                _ownKeys.Add(key);
            }
            catch
            {
                // 放不进去不影响其它键
            }
        }

        /// <summary>把我们自己放进去的那几个键撤掉，交还给系统（绝不碰系统的键）。</summary>
        private static void Drop(ResourceDictionary resources, string[] keys)
        {
            foreach (var key in keys)
            {
                if (!_ownKeys.Remove(key)) continue;

                try
                {
                    resources.Remove(key);
                }
                catch
                {
                    // 删不掉不影响其它键
                }
            }
        }

        /// <summary>我们往应用级资源里放过的那几个键（只有这些允许被 Drop）。</summary>
        private static readonly HashSet<string> _ownKeys = new();

        /// <summary>
        /// 把软件里选的主题套到一个**独立窗口**上（托盘悬浮窗、每日总结浮窗）。
        /// ★ 这些窗口不在主窗口的可视树里，主窗口设的 RequestedTheme 管不到它们；
        ///   不显式设一次，它们只会跟随**系统**主题 —— 用户选浅色、系统是深色时，
        ///   这两扇窗仍是深色，与"全软件浅色"对不上。
        /// </summary>
        internal static void ApplyThemeTo(FrameworkElement? root, string? theme)
        {
            if (root is null) return;

            root.RequestedTheme = theme switch
            {
                "light" => ElementTheme.Light,
                "dark" => ElementTheme.Dark,
                _ => ElementTheme.Default,
            };
        }

        /// <summary>
        /// 让一棵可视树**重新取一遍** {ThemeResource ...}。
        /// ★ 两处调用：改完**强调色**（RefreshAppearance）、以及切完**深浅主题**（ApplyTheme）。
        ///   后者必须调 —— 浅色分支会把深色模式 Own 进应用级资源的按钮画刷**删键**交还系统，
        ///   删键不会通知已经解析过的控件重查，它们手里还留着深色的白画刷，
        ///   表现就是"浅底白字、悬停才恢复"。
        ///
        /// ★ 为什么必须有这一步：Application.Current.Resources 里换了画刷之后，
        ///   已经解析过的 ThemeResource 不会自己回头再查一次 ——
        ///   属性系统只在"主题发生变化"时才重新求值。
        ///   表现就是"点了主题色没反应，切到别的页面（重新解析）才变色"。
        ///
        /// ★ 做法：把 RequestedTheme 先翻到相反那一档、再翻回来。
        ///   两次赋值之间不会插进渲染帧，所以用户看不到闪烁，但整棵树会重取一遍资源。
        ///
        /// ★ 覆盖范围：传进来的那棵树（主窗口的 RootGrid = 侧栏 + 按钮 + 当前页全部控件）。
        ///   独立窗口（托盘悬浮窗、每日总结浮窗、更新提示）各自设主题，下次打开时自然是新颜色。
        /// </summary>
        internal static void RefreshResources(FrameworkElement? root)
        {
            if (root is null) return;

            try
            {
                var current = root.RequestedTheme;

                root.RequestedTheme = current == ElementTheme.Dark
                    ? ElementTheme.Light
                    : ElementTheme.Dark;

                root.RequestedTheme = current;
            }
            catch
            {
                // 刷新失败不影响设置本身：设置已经存好了，下次打开软件就是新颜色
            }
        }

        /// <summary>
        /// 字号缩放：重写界面上那几套文字样式的字号。
        /// ★ 样式是按 {StaticResource} 在页面解析时取用的，所以改完对**之后创建的页面**生效；
        ///   设置页改完会顺手重建一次主界面，就是为了让当前这屏也立刻变。
        /// </summary>
        private static void ApplyFontScale(string? scaleKey)
        {
            var scale = Find(FontScales, scaleKey, "standard");
            var resources = Application.Current.Resources;

            foreach (var (styleKey, baseSize) in TextStyles)
            {
                try
                {
                    var style = new Style(typeof(TextBlock));
                    style.Setters.Add(new Setter(TextBlock.FontSizeProperty, baseSize * scale.Factor));
                    resources[styleKey] = style;
                }
                catch
                {
                    // 某一套样式取不到不影响其它几套
                }
            }
        }

        /// <summary>两个颜色按比例相混（ratio = 后者的占比）。</summary>
        private static Color Mix(Color a, Color b, double ratio)
        {
            ratio = Math.Clamp(ratio, 0, 1);
            return Color.FromArgb(
                255,
                (byte)Math.Round(a.R + (b.R - a.R) * ratio),
                (byte)Math.Round(a.G + (b.G - a.G) * ratio),
                (byte)Math.Round(a.B + (b.B - a.B) * ratio));
        }
    }
}
