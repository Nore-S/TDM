using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace TDM.Services
{
    /// <summary>
    /// Shared menu infrastructure for all tabs. Creates template-based ContextMenus
    /// matching the PM visual style with rounded corners, clean separators, hover
    /// highlights, fade-animated submenus, delayed submenu switching, quick action
    /// bars, and instant-swap arrow indicators on category items.
    /// </summary>
    public static class MenuHelper
    {
        // ── Shared palette ────────────────────────────────────────
        public static readonly Brush Bg = Freeze(
            new SolidColorBrush(Color.FromRgb(0x1D, 0x23, 0x2B))
        );
        public static readonly Brush Border = Freeze(
            new SolidColorBrush(Color.FromRgb(0x3C, 0x46, 0x56))
        );
        public static readonly Brush Text = Freeze(
            new SolidColorBrush(Color.FromRgb(0xB0, 0xC4, 0xDE))
        );
        public static readonly Brush Hover = Freeze(
            new SolidColorBrush(Color.FromRgb(0x2A, 0x34, 0x45))
        );
        public static readonly Brush Sep = Freeze(
            new SolidColorBrush(Color.FromRgb(0x2A, 0x34, 0x45))
        );
        public static readonly Brush Dim = Freeze(
            new SolidColorBrush(Color.FromRgb(0x50, 0x60, 0x68))
        );
        public static readonly Brush Green = Freeze(
            new SolidColorBrush(Color.FromRgb(0x6B, 0xDB, 0x8A))
        );
        public static readonly Brush Red = Freeze(
            new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x6B))
        );
        public static readonly Brush Orange = Freeze(
            new SolidColorBrush(Color.FromRgb(0xFF, 0xB3, 0x47))
        );
        public static readonly Brush Blue = Freeze(
            new SolidColorBrush(Color.FromRgb(0x6B, 0xA3, 0xFF))
        );

        private static Brush Freeze(SolidColorBrush b)
        {
            b.Freeze();
            return b;
        }

        // ── Cached styles (one set for all tabs) ──────────────────
        private static Style? _itemStyle;
        private static Style? _sepStyle;
        private static Style? _cmStyle;

        // ── Delayed submenu switching ─────────────────────────────
        private static DispatcherTimer? _subTimer;
        private static MenuItem? _pendingItem;

        // ── MenuItem Style (matches PM design) ────────────────────
        public static Style GetItemStyle()
        {
            if (_itemStyle != null)
                return _itemStyle;
            var s = new Style(typeof(MenuItem));
            s.Setters.Add(new Setter(MenuItem.ForegroundProperty, Text));
            s.Setters.Add(new Setter(MenuItem.FontSizeProperty, 12d));
            s.Setters.Add(new Setter(MenuItem.PaddingProperty, new Thickness(10, 6, 10, 6)));
            s.Setters.Add(new Setter(MenuItem.CursorProperty, Cursors.Hand));
            s.Setters.Add(new Setter(MenuItem.OverridesDefaultStyleProperty, true));

            var tmpl = new ControlTemplate(typeof(MenuItem));
            var grid = new FrameworkElementFactory(typeof(Grid));

            var bd = new FrameworkElementFactory(typeof(System.Windows.Controls.Border), "Bd");
            bd.SetValue(System.Windows.Controls.Border.BackgroundProperty, Brushes.Transparent);
            bd.SetValue(System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(4));
            bd.SetValue(
                System.Windows.Controls.Border.PaddingProperty,
                new TemplateBindingExtension(MenuItem.PaddingProperty)
            );
            bd.SetValue(System.Windows.Controls.Border.MarginProperty, new Thickness(1));
            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.ContentSourceProperty, "Header");
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            bd.AppendChild(cp);
            grid.AppendChild(bd);

            var popup = new FrameworkElementFactory(typeof(Popup), "PART_Popup");
            popup.SetBinding(
                Popup.IsOpenProperty,
                new System.Windows.Data.Binding("IsSubmenuOpen")
                {
                    RelativeSource = new System.Windows.Data.RelativeSource(
                        System.Windows.Data.RelativeSourceMode.TemplatedParent
                    ),
                }
            );
            popup.SetValue(Popup.PlacementProperty, PlacementMode.Right);
            popup.SetValue(Popup.AllowsTransparencyProperty, true);
            popup.SetValue(Popup.FocusableProperty, false);
            popup.SetValue(Popup.PopupAnimationProperty, PopupAnimation.Fade);
            popup.SetValue(Popup.HorizontalOffsetProperty, -2d);
            var popBd = new FrameworkElementFactory(typeof(System.Windows.Controls.Border));
            popBd.SetValue(System.Windows.Controls.Border.BackgroundProperty, Bg);
            popBd.SetValue(System.Windows.Controls.Border.BorderBrushProperty, Border);
            popBd.SetValue(
                System.Windows.Controls.Border.BorderThicknessProperty,
                new Thickness(1)
            );
            popBd.SetValue(
                System.Windows.Controls.Border.CornerRadiusProperty,
                new CornerRadius(6)
            );
            popBd.SetValue(System.Windows.Controls.Border.PaddingProperty, new Thickness(2));
            var sp = new FrameworkElementFactory(typeof(StackPanel));
            sp.SetValue(StackPanel.IsItemsHostProperty, true);
            sp.SetValue(
                KeyboardNavigation.DirectionalNavigationProperty,
                KeyboardNavigationMode.Cycle
            );
            popBd.AppendChild(sp);
            popup.AppendChild(popBd);
            grid.AppendChild(popup);
            tmpl.VisualTree = grid;

            tmpl.Triggers.Add(
                MakeTrigger(
                    MenuItem.IsHighlightedProperty,
                    true,
                    System.Windows.Controls.Border.BackgroundProperty,
                    Hover,
                    "Bd"
                )
            );
            tmpl.Triggers.Add(
                MakeTrigger(MenuItem.IsEnabledProperty, false, MenuItem.ForegroundProperty, Dim)
            );
            tmpl.Triggers.Add(
                MakeTrigger(
                    MenuItem.HasItemsProperty,
                    false,
                    UIElement.VisibilityProperty,
                    Visibility.Collapsed,
                    "PART_Popup"
                )
            );

            s.Setters.Add(new Setter(MenuItem.TemplateProperty, tmpl));
            s.Seal();
            _itemStyle = s;
            return s;
        }

        private static Trigger MakeTrigger(
            DependencyProperty prop,
            object val,
            DependencyProperty target,
            object setVal,
            string? targetName = null
        )
        {
            var t = new Trigger { Property = prop, Value = val };
            t.Setters.Add(
                targetName != null
                    ? new Setter(target, setVal, targetName)
                    : new Setter(target, setVal)
            );
            return t;
        }

        // ── Separator Style ───────────────────────────────────────
        public static Style GetSepStyle()
        {
            if (_sepStyle != null)
                return _sepStyle;
            var s = new Style(typeof(Separator));
            s.Setters.Add(new Setter(Separator.BackgroundProperty, Sep));
            s.Setters.Add(new Setter(Separator.MarginProperty, new Thickness(6, 3, 6, 3)));
            s.Setters.Add(new Setter(Separator.HeightProperty, 1d));
            var tmpl = new ControlTemplate(typeof(Separator));
            var b = new FrameworkElementFactory(typeof(System.Windows.Controls.Border));
            b.SetBinding(
                System.Windows.Controls.Border.BackgroundProperty,
                new System.Windows.Data.Binding("Background")
                {
                    RelativeSource = new System.Windows.Data.RelativeSource(
                        System.Windows.Data.RelativeSourceMode.TemplatedParent
                    ),
                }
            );
            b.SetBinding(
                System.Windows.Controls.Border.HeightProperty,
                new System.Windows.Data.Binding("Height")
                {
                    RelativeSource = new System.Windows.Data.RelativeSource(
                        System.Windows.Data.RelativeSourceMode.TemplatedParent
                    ),
                }
            );
            tmpl.VisualTree = b;
            s.Setters.Add(new Setter(Separator.TemplateProperty, tmpl));
            s.Seal();
            _sepStyle = s;
            return s;
        }

        // ── ContextMenu Style ─────────────────────────────────────
        public static Style GetCmStyle()
        {
            if (_cmStyle != null)
                return _cmStyle;
            var s = new Style(typeof(ContextMenu));
            s.Setters.Add(new Setter(ContextMenu.BackgroundProperty, Bg));
            s.Setters.Add(new Setter(ContextMenu.ForegroundProperty, Text));
            s.Setters.Add(new Setter(ContextMenu.BorderBrushProperty, Border));
            s.Setters.Add(new Setter(ContextMenu.BorderThicknessProperty, new Thickness(1)));
            s.Setters.Add(new Setter(ContextMenu.PaddingProperty, new Thickness(2)));
            var tmpl = new ControlTemplate(typeof(ContextMenu));
            var bd = new FrameworkElementFactory(typeof(System.Windows.Controls.Border));
            bd.SetBinding(
                System.Windows.Controls.Border.BackgroundProperty,
                new System.Windows.Data.Binding("Background")
                {
                    RelativeSource = new System.Windows.Data.RelativeSource(
                        System.Windows.Data.RelativeSourceMode.TemplatedParent
                    ),
                }
            );
            bd.SetBinding(
                System.Windows.Controls.Border.BorderBrushProperty,
                new System.Windows.Data.Binding("BorderBrush")
                {
                    RelativeSource = new System.Windows.Data.RelativeSource(
                        System.Windows.Data.RelativeSourceMode.TemplatedParent
                    ),
                }
            );
            bd.SetBinding(
                System.Windows.Controls.Border.BorderThicknessProperty,
                new System.Windows.Data.Binding("BorderThickness")
                {
                    RelativeSource = new System.Windows.Data.RelativeSource(
                        System.Windows.Data.RelativeSourceMode.TemplatedParent
                    ),
                }
            );
            bd.SetValue(System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(8));
            bd.SetBinding(
                System.Windows.Controls.Border.PaddingProperty,
                new System.Windows.Data.Binding("Padding")
                {
                    RelativeSource = new System.Windows.Data.RelativeSource(
                        System.Windows.Data.RelativeSourceMode.TemplatedParent
                    ),
                }
            );
            var host = new FrameworkElementFactory(typeof(StackPanel));
            host.SetValue(StackPanel.IsItemsHostProperty, true);
            host.SetValue(
                KeyboardNavigation.DirectionalNavigationProperty,
                KeyboardNavigationMode.Cycle
            );
            bd.AppendChild(host);
            tmpl.VisualTree = bd;
            s.Setters.Add(new Setter(ContextMenu.TemplateProperty, tmpl));
            s.Seal();
            _cmStyle = s;
            return s;
        }

        // ── Factory methods ───────────────────────────────────────

        /// <summary>Create a styled ContextMenu.</summary>
        public static ContextMenu MakeMenu()
        {
            var cm = new ContextMenu { Style = GetCmStyle(), HasDropShadow = true };
            cm.Resources[typeof(MenuItem)] = GetItemStyle();
            cm.Resources[typeof(Separator)] = GetSepStyle();
            return cm;
        }

        /// <summary>Create a normal menu item with optional click action.</summary>
        public static MenuItem MakeItem(
            string header,
            Brush fg,
            Action? click = null,
            bool enabled = true
        )
        {
            var mi = new MenuItem
            {
                Header = header,
                Foreground = fg,
                FontSize = 12,
                Padding = new Thickness(10, 6, 10, 6),
                Cursor = Cursors.Hand,
                IsEnabled = enabled,
                Style = GetItemStyle(),
            };
            if (click != null)
                mi.Click += (_, _) => click();
            return mi;
        }

        /// <summary>
        /// Create a category header with submenu. Has a ► arrow indicator on the
        /// right that instantly switches the submenu, while hovering the text area
        /// uses a 250 ms delay to prevent accidental switches.
        /// </summary>
        public static MenuItem MakeCategory(string header, Brush accent)
        {
            // Build header content: text | ► instant-swap zone (with visible divider)
            var grid = new Grid();
            grid.ColumnDefinitions.Add(
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }
            );
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var txt = new System.Windows.Controls.TextBlock
            {
                Text = header,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(txt, 0);
            grid.Children.Add(txt);

            // Vertical divider line separating text from instant-swap zone
            var divider = new System.Windows.Controls.Border
            {
                Width = 1,
                Background = Sep,
                Margin = new Thickness(10, -4, 0, -4),
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            Grid.SetColumn(divider, 1);
            grid.Children.Add(divider);

            // Instant-swap hit zone: arrow + padding for easy hovering
            var arrowZone = new System.Windows.Controls.Border
            {
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                ToolTip = "Quick switch (instant)",
                Padding = new Thickness(6, 0, 2, 0),
            };
            var arrow = new System.Windows.Controls.TextBlock
            {
                Text = "►",
                FontSize = 8,
                Foreground = Dim,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            arrowZone.Child = arrow;
            Grid.SetColumn(arrowZone, 2);
            grid.Children.Add(arrowZone);

            var mi = new MenuItem
            {
                Header = grid,
                Foreground = accent,
                FontWeight = FontWeights.SemiBold,
                FontSize = 12,
                Style = GetItemStyle(),
            };

            // Arrow zone: instant switch on hover (no delay)
            arrowZone.MouseEnter += (_, _) =>
            {
                _subTimer?.Stop();
                _pendingItem = null;
                arrow.Foreground = accent;
                arrowZone.Background = Hover;
                divider.Background = accent;
                // Close siblings and open this instantly
                var parent = ItemsControl.ItemsControlFromItemContainer(mi);
                if (parent != null)
                    foreach (var obj in parent.Items)
                        if (obj is MenuItem o && o != mi)
                            o.IsSubmenuOpen = false;
                mi.IsSubmenuOpen = true;
            };
            arrowZone.MouseLeave += (_, _) =>
            {
                arrow.Foreground = Dim;
                arrowZone.Background = Brushes.Transparent;
                divider.Background = Sep;
            };

            // Main area: delayed switch (250 ms) when another submenu is open
            mi.MouseEnter += (s, _) =>
            {
                if (s is not MenuItem m || !m.HasItems)
                    return;
                var parent = ItemsControl.ItemsControlFromItemContainer(m);
                bool anyOtherOpen = false;
                if (parent != null)
                    foreach (var obj in parent.Items)
                        if (obj is MenuItem other && other != m && other.IsSubmenuOpen)
                        {
                            anyOtherOpen = true;
                            break;
                        }

                if (!anyOtherOpen)
                {
                    m.IsSubmenuOpen = true;
                    return;
                }

                _subTimer?.Stop();
                _pendingItem = m;
                _subTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
                _subTimer.Tick += (_, _) =>
                {
                    _subTimer.Stop();
                    if (_pendingItem == m)
                    {
                        if (parent != null)
                            foreach (var obj in parent.Items)
                                if (obj is MenuItem o && o != m)
                                    o.IsSubmenuOpen = false;
                        m.IsSubmenuOpen = true;
                    }
                };
                _subTimer.Start();
            };
            mi.MouseLeave += (s, _) =>
            {
                if (s is MenuItem m && _pendingItem == m)
                {
                    _subTimer?.Stop();
                    _pendingItem = null;
                }
            };

            return mi;
        }

        /// <summary>Create a styled separator.</summary>
        public static Separator MakeSep()
        {
            return new Separator { Style = GetSepStyle() };
        }

        /// <summary>Create an icon-only quick action button for the quick bar.</summary>
        public static Button MakeQuickBtn(
            string icon,
            string tooltip,
            Brush fg,
            ContextMenu cm,
            Action click
        )
        {
            var btn = new Button
            {
                Content = icon,
                ToolTip = tooltip,
                FontSize = 14,
                Width = 32,
                Height = 28,
                Background = Brushes.Transparent,
                Foreground = fg,
                BorderThickness = new Thickness(1),
                BorderBrush = Border,
                Cursor = Cursors.Hand,
                Margin = new Thickness(2, 0, 2, 0),
                Padding = new Thickness(0),
                VerticalContentAlignment = VerticalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Center,
            };
            btn.Style = null;
            btn.MouseEnter += (_, _) =>
            {
                btn.Background = Hover;
                btn.BorderBrush = fg;
            };
            btn.MouseLeave += (_, _) =>
            {
                btn.Background = Brushes.Transparent;
                btn.BorderBrush = Border;
            };
            btn.Click += (_, _) =>
            {
                cm.IsOpen = false;
                click();
            };
            return btn;
        }

        /// <summary>Create a quick action bar (horizontal icon strip) as a non-interactive menu row.</summary>
        public static MenuItem MakeQuickBar(StackPanel panel)
        {
            var bar = new MenuItem { StaysOpenOnClick = true, Focusable = false };
            bar.OverridesDefaultStyle = true;
            var tmpl = new ControlTemplate(typeof(MenuItem));
            var bd = new FrameworkElementFactory(typeof(System.Windows.Controls.Border));
            bd.SetValue(System.Windows.Controls.Border.BackgroundProperty, Brushes.Transparent);
            bd.SetValue(System.Windows.Controls.Border.PaddingProperty, new Thickness(4, 4, 4, 2));
            var cpF = new FrameworkElementFactory(typeof(ContentPresenter));
            cpF.SetValue(ContentPresenter.ContentSourceProperty, "Header");
            bd.AppendChild(cpF);
            tmpl.VisualTree = bd;
            bar.Template = tmpl;
            bar.Header = panel;
            return bar;
        }
    }
}
