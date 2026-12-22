using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Utils;
using Microsoft.VisualStudio.Shell;
using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DeepSeek_v4_for_VisualStudio.View
{
    /// <summary>
    /// 主题相关方法：检测 VS 主题、切换浅色/深色模式、更新 WPF 控件颜色。
    /// </summary>
    public partial class DeepSeekChatControl
    {
        #region Theme

        /// <summary>
        /// VS 主题或用户设置变更时触发。
        /// </summary>
        private async void OnThemeChanged(bool isLight)
        {
            if (_isApplyingTheme) return;
            _isApplyingTheme = true;
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                ApplyWpfTheme(isLight);
                await ReloadWebViewForThemeAsync();
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Theme] Failed to apply theme: {ex.Message}");
            }
            finally
            {
                _isApplyingTheme = false;
            }
        }

        /// <summary>
        /// 应用 WPF 控件颜色主题。
        /// </summary>
        private void ApplyWpfTheme(bool isLight)
        {
            if (isLight)
            {
                ApplyWpfLightTheme();
            }
            else
            {
                ApplyWpfDarkTheme();
            }
        }

        /// <summary>
        /// 应用 WPF 深色主题颜色（原有样式）。
        /// </summary>
        private void ApplyWpfDarkTheme()
        {
            var panelBg = new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x2D));
            var panelBorder = new SolidColorBrush(Color.FromRgb(0x3F, 0x3F, 0x46));
            var textColor = new SolidColorBrush(Color.FromRgb(0xD4, 0xD4, 0xD4));
            var mutedText = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88));
            var accentBlue = new SolidColorBrush(Color.FromRgb(0x6C, 0xAF, 0xD9));
            var accentGreen = new SolidColorBrush(Color.FromRgb(0x4E, 0xC9, 0xB0));
            var inputBg = new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x2D));

            ApplyWpfColors(panelBg, panelBorder, textColor, mutedText, accentBlue, accentGreen, inputBg);
        }

        /// <summary>
        /// 应用 WPF 浅色主题颜色。
        /// </summary>
        private void ApplyWpfLightTheme()
        {
            var panelBg = new SolidColorBrush(Color.FromRgb(0xF0, 0xF0, 0xF0));
            var panelBorder = new SolidColorBrush(Color.FromRgb(0xD0, 0xD0, 0xD0));
            var textColor = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33));
            var mutedText = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88));
            var accentBlue = new SolidColorBrush(Color.FromRgb(0x00, 0x78, 0xD4));
            var accentGreen = new SolidColorBrush(Color.FromRgb(0x2E, 0xA8, 0x7A));
            var inputBg = new SolidColorBrush(Color.FromRgb(0xF5, 0xF5, 0xF5));

            ApplyWpfColors(panelBg, panelBorder, textColor, mutedText, accentBlue, accentGreen, inputBg);
        }

        /// <summary>
        /// 将主题颜色应用到所有 WPF 控件。
        /// </summary>
        private void ApplyWpfColors(
            SolidColorBrush panelBg, SolidColorBrush panelBorder,
            SolidColorBrush textColor, SolidColorBrush mutedText,
            SolidColorBrush accentBlue, SolidColorBrush accentGreen,
            SolidColorBrush inputBg)
        {
            try
            {
                bool isLight = textColor.Color.R < 0x80;
                var dangerText = new SolidColorBrush(Color.FromRgb(0xE0, 0x78, 0x78));

                // ── 替换 ComboBox / ComboBoxItem / CheckBox 隐式样式 ──
                ReplaceComboBoxStyles(isLight, panelBg, panelBorder, textColor, mutedText, accentBlue);

                // ── 会话选择栏 ──
                ApplyBorderBrush(FindParentBorder(SessionComboBox), panelBg, panelBorder);
                if (SessionComboBox != null) SessionComboBox.Foreground = textColor;

                // ── 状态栏 ──
                ApplyBorderBrush(FindParentBorder(StatusLabel), panelBg, panelBorder);
                if (StatusLabel != null) StatusLabel.Foreground = mutedText;
                if (ConversationElapsedLabel != null) ConversationElapsedLabel.Foreground = mutedText;

                // ── 文件改动列表（聊天区与状态行之间）──
                if (ChangeSummaryArea != null)
                {
                    ChangeSummaryArea.Background = panelBg;
                    ChangeSummaryArea.BorderBrush = panelBorder;
                }
                if (ChangeSummaryTitle != null) ChangeSummaryTitle.Foreground = textColor;
                if (ChangeSummaryChevron != null) ChangeSummaryChevron.Foreground = mutedText;
                if (ChangeFileListBox != null) ChangeFileListBox.Foreground = textColor;
                if (ChangeSummaryApplyAllButton != null)
                {
                    ChangeSummaryApplyAllButton.Background = accentBlue;
                    ChangeSummaryApplyAllButton.BorderBrush = accentBlue;
                }
                if (ChangeSummaryRevertAllButton != null)
                    ChangeSummaryRevertAllButton.Foreground = dangerText;

                // ── 输入区 ──
                if (InputTextBox != null)
                {
                    InputTextBox.Foreground = textColor;
                    InputTextBox.CaretBrush = textColor;
                }
                if (InputPlaceholder != null)
                    InputPlaceholder.Foreground = mutedText;
                ApplyBorderBrush(FindParentBorder(InputTextBox), inputBg, panelBorder);

                // 输入区底色会随主题变化，高亮层的蓝色与覆盖底色需要同步重算
                RefreshInputHighlightTheme();

                // ── 审批控制栏 ──
                ApplyBorderBrush(FindParentBorder(ApprovalModeComboBox), panelBg, panelBorder);
                if (ApprovalAreaBorder != null)
                {
                    ApprovalAreaBorder.Background = panelBg;
                    ApprovalAreaBorder.BorderBrush = panelBorder;
                }
                if (ApprovalModeLabel != null) ApprovalModeLabel.Foreground = textColor;
                if (BalanceLabel != null) BalanceLabel.Foreground = mutedText;

                // ── P-B 历史浮层与标题 ──
                if (HistoryPopupBorder != null)
                {
                    HistoryPopupBorder.Background = panelBg;
                    HistoryPopupBorder.BorderBrush = panelBorder;
                }
                if (HistoryListBox != null) HistoryListBox.Foreground = textColor;
                UpdateChromeThemeBrushes(isLight);
                if (CurrentSessionTitle != null) CurrentSessionTitle.Foreground = textColor;
                // 标题栏就地编辑框：前景/光标/背景/边框都跟随主题，深色下不能落回 WPF 默认白底。
                if (CurrentSessionTitleEditor != null)
                {
                    CurrentSessionTitleEditor.Foreground = textColor;
                    CurrentSessionTitleEditor.CaretBrush = textColor;
                    CurrentSessionTitleEditor.Background = inputBg;
                    CurrentSessionTitleEditor.BorderBrush = panelBorder;
                }
                // Update the "审批模式:" label (TextBlock sibling of ApprovalModeComboBox)
                UpdateApprovalLabel(panelBg, textColor);
                if (ApprovalModeComboBox != null) ApprovalModeComboBox.Foreground = textColor;

                // ── 模型/Effort/WebSearch ComboBox 文字颜色 ──
                if (ModelComboBox != null) ModelComboBox.Foreground = textColor;
                if (EffortComboBox != null) EffortComboBox.Foreground = textColor;
                if (WebSearchEngineComboBox != null) WebSearchEngineComboBox.Foreground = textColor;

                // ── CheckBox 文字颜色 ──
                if (ThinkingCheckBox != null) ThinkingCheckBox.Foreground = textColor;

                // ── 按钮文字颜色 ──
                if (ClearButton != null)
                {
                    ClearButton.Foreground = textColor;
                    ClearButton.BorderBrush = panelBorder;
                }
                if (QuickSettingsButton != null) QuickSettingsButton.Foreground = textColor;
                // 发送/停止按钮使用 AccentButton 样式：白字 + 强调底色，不随主题覆盖前景色
                if (NewChatButton != null) NewChatButton.Foreground = accentGreen;
                if (UploadButton != null) UploadButton.Foreground = new SolidColorBrush(Color.FromRgb(0xCE, 0x91, 0x78));
                if (DeleteSessionButton != null) DeleteSessionButton.Foreground = mutedText;
                if (AddContextButton != null) AddContextButton.Foreground = accentBlue;
                // 联网搜索开关的前景色由运行状态决定（见 UpdateWebSearchToggleAppearance），
                // 主题应用后重新着色，避免被统一覆盖成灰色而丢失开启状态的蓝色高亮。
                UpdateWebSearchToggleAppearance();

                // ── 添加上下文弹出菜单项颜色 ──
                UpdatePopupMenuItems(isLight, panelBg, textColor);

                // ── Skill/Agent 建议弹出框 ──
                UpdateSuggestionPopups(isLight, panelBg, panelBorder, textColor);

                // ── 余额栏 ──
                if (BalanceBar != null)
                {
                    ApplyBorderBrush(BalanceBar, panelBg, panelBorder);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Theme] ApplyWpfColors error: {ex.Message}");
            }
        }

        private static void ApplyBorderBrush(Border? border, SolidColorBrush bg, SolidColorBrush borderBrush)
        {
            if (border == null) return;
            border.Background = bg;
            border.BorderBrush = borderBrush;
        }

        /// <summary>
        /// 向上查找最近的 Border 父元素。
        /// </summary>
        private static Border? FindParentBorder(DependencyObject? child)
        {
            if (child == null) return null;
            var parent = System.Windows.Media.VisualTreeHelper.GetParent(child);
            while (parent != null)
            {
                if (parent is Border border)
                    return border;
                parent = System.Windows.Media.VisualTreeHelper.GetParent(parent);
            }
            return null;
        }

        /// <summary>
        /// 替换 ComboBox / ComboBoxItem / CheckBox 隐式样式为当前主题版本。
        /// </summary>
        private void ReplaceComboBoxStyles(bool isLight,
            SolidColorBrush panelBg, SolidColorBrush panelBorder,
            SolidColorBrush textColor, SolidColorBrush mutedText,
            SolidColorBrush accentBlue)
        {
            var resources = this.Resources;

            // ComboBox toggle color
            var toggleBg = isLight
                ? new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xE8))
                : new SolidColorBrush(Color.FromRgb(0x3C, 0x3C, 0x3C));
            var toggleHoverBg = isLight
                ? new SolidColorBrush(Color.FromRgb(0xD8, 0xD8, 0xD8))
                : new SolidColorBrush(Color.FromRgb(0x4A, 0x4A, 0x4A));
            var toggleHoverBorder = isLight
                ? new SolidColorBrush(Color.FromRgb(0xB0, 0xB0, 0xB0))
                : new SolidColorBrush(Color.FromRgb(0x66, 0x66, 0x66));
            var arrowColor = isLight
                ? new SolidColorBrush(Color.FromRgb(0x66, 0x66, 0x66))
                : new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88));
            var dropdownBg = isLight
                ? new SolidColorBrush(Color.FromRgb(0xF5, 0xF5, 0xF5))
                : new SolidColorBrush(Color.FromRgb(0x3C, 0x3C, 0x3C));
            var itemHighlightBg = isLight
                ? new SolidColorBrush(Color.FromRgb(0xD0, 0xD0, 0xD0))
                : new SolidColorBrush(Color.FromRgb(0x50, 0x50, 0x50));
            var itemSelectedBg = isLight
                ? new SolidColorBrush(Color.FromRgb(0xCC, 0xE4, 0xF7))
                : new SolidColorBrush(Color.FromRgb(0x26, 0x4F, 0x78));

            // ── ComboBox style ──
            var comboStyle = new Style(typeof(ComboBox));
            comboStyle.Setters.Add(new Setter(ComboBox.BackgroundProperty, toggleBg));
            comboStyle.Setters.Add(new Setter(ComboBox.ForegroundProperty, textColor));
            comboStyle.Setters.Add(new Setter(ComboBox.BorderBrushProperty, panelBorder));
            comboStyle.Setters.Add(new Setter(ComboBox.BorderThicknessProperty, new Thickness(1)));
            comboStyle.Setters.Add(new Setter(ComboBox.PaddingProperty, new Thickness(8, 3, 0, 3)));
            comboStyle.Setters.Add(new Setter(ComboBox.FontSizeProperty, 12.0));
            comboStyle.Setters.Add(new Setter(ComboBox.MinHeightProperty, 22.0));
            comboStyle.Setters.Add(new Setter(ComboBox.SnapsToDevicePixelsProperty, true));

            var comboTemplate = new ControlTemplate(typeof(ComboBox));
            // ToggleButton
            var toggleBtnFactory = new FrameworkElementFactory(typeof(ToggleButton), "ToggleButton");
            toggleBtnFactory.SetValue(ToggleButton.BackgroundProperty, new TemplateBindingExtension(ComboBox.BackgroundProperty));
            toggleBtnFactory.SetValue(ToggleButton.BorderBrushProperty, new TemplateBindingExtension(ComboBox.BorderBrushProperty));
            toggleBtnFactory.SetValue(ToggleButton.BorderThicknessProperty, new TemplateBindingExtension(ComboBox.BorderThicknessProperty));
            toggleBtnFactory.SetBinding(ToggleButton.IsCheckedProperty, new System.Windows.Data.Binding("IsDropDownOpen")
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent),
                Mode = System.Windows.Data.BindingMode.TwoWay
            });
            toggleBtnFactory.SetValue(ToggleButton.FocusableProperty, false);
            toggleBtnFactory.SetValue(ToggleButton.ClickModeProperty, ClickMode.Press);

            var toggleBtnTemplate = new ControlTemplate(typeof(ToggleButton));
            var toggleBorder = new FrameworkElementFactory(typeof(Border), "ToggleBorder");
            toggleBorder.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(ToggleButton.BackgroundProperty));
            toggleBorder.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(ToggleButton.BorderBrushProperty));
            toggleBorder.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(ToggleButton.BorderThicknessProperty));
            toggleBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
            toggleBorder.SetValue(Border.SnapsToDevicePixelsProperty, true);

            var toggleGrid = new FrameworkElementFactory(typeof(Grid));
            var col1 = new FrameworkElementFactory(typeof(ColumnDefinition));
            col1.SetValue(ColumnDefinition.WidthProperty, new GridLength(1, GridUnitType.Star));
            var col2 = new FrameworkElementFactory(typeof(ColumnDefinition));
            col2.SetValue(ColumnDefinition.WidthProperty, new GridLength(20));
            toggleGrid.AppendChild(col1);
            toggleGrid.AppendChild(col2);

            var contentPresenter = new FrameworkElementFactory(typeof(ContentPresenter));
            contentPresenter.SetValue(Grid.ColumnProperty, 0);
            contentPresenter.SetValue(FrameworkElement.MarginProperty, new Thickness(6, 3, 0, 3));
            contentPresenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
            contentPresenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            contentPresenter.SetValue(ContentPresenter.RecognizesAccessKeyProperty, true);
            toggleGrid.AppendChild(contentPresenter);

            var arrowPath = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path));
            arrowPath.SetValue(Grid.ColumnProperty, 1);
            arrowPath.SetValue(System.Windows.Shapes.Path.DataProperty, System.Windows.Media.Geometry.Parse("M0,0 L4,4 L8,0"));
            arrowPath.SetValue(System.Windows.Shapes.Path.FillProperty, arrowColor);
            arrowPath.SetValue(System.Windows.Shapes.Path.StrokeProperty, arrowColor);
            arrowPath.SetValue(System.Windows.Shapes.Path.StrokeThicknessProperty, 1.0);
            arrowPath.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            arrowPath.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            toggleGrid.AppendChild(arrowPath);

            toggleBorder.AppendChild(toggleGrid);
            toggleBtnTemplate.VisualTree = toggleBorder;

            var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, toggleHoverBg, "ToggleBorder"));
            hoverTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, toggleHoverBorder, "ToggleBorder"));
            toggleBtnTemplate.Triggers.Add(hoverTrigger);

            toggleBtnFactory.SetValue(ToggleButton.TemplateProperty, toggleBtnTemplate);
            comboTemplate.VisualTree = CreateComboRoot(toggleBtnFactory, dropdownBg, panelBorder);

            comboStyle.Setters.Add(new Setter(ComboBox.TemplateProperty, comboTemplate));
            resources[typeof(ComboBox)] = comboStyle;

            // ── ComboBoxItem style ──
            var comboItemStyle = new Style(typeof(ComboBoxItem));
            comboItemStyle.Setters.Add(new Setter(ComboBoxItem.BackgroundProperty, dropdownBg));
            comboItemStyle.Setters.Add(new Setter(ComboBoxItem.ForegroundProperty, textColor));
            comboItemStyle.Setters.Add(new Setter(ComboBoxItem.PaddingProperty, new Thickness(8, 4, 8, 4)));

            var itemTemplate = new ControlTemplate(typeof(ComboBoxItem));
            var itemBorder = new FrameworkElementFactory(typeof(Border), "Border");
            itemBorder.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(ComboBoxItem.BackgroundProperty));
            itemBorder.SetValue(Border.PaddingProperty, new TemplateBindingExtension(ComboBoxItem.PaddingProperty));
            itemBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(2));
            itemBorder.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
            itemTemplate.VisualTree = itemBorder;

            var highlightTrigger = new Trigger { Property = ComboBoxItem.IsHighlightedProperty, Value = true };
            highlightTrigger.Setters.Add(new Setter(Border.BackgroundProperty, itemHighlightBg, "Border"));
            itemTemplate.Triggers.Add(highlightTrigger);

            var selectedTrigger = new Trigger { Property = ComboBoxItem.IsSelectedProperty, Value = true };
            selectedTrigger.Setters.Add(new Setter(Border.BackgroundProperty, itemSelectedBg, "Border"));
            itemTemplate.Triggers.Add(selectedTrigger);

            comboItemStyle.Setters.Add(new Setter(ComboBoxItem.TemplateProperty, itemTemplate));
            resources[typeof(ComboBoxItem)] = comboItemStyle;

            // ── CheckBox style ──
            var checkBoxStyle = new Style(typeof(CheckBox));
            checkBoxStyle.Setters.Add(new Setter(CheckBox.ForegroundProperty, textColor));
            checkBoxStyle.Setters.Add(new Setter(CheckBox.FontSizeProperty, 12.0));
            checkBoxStyle.Setters.Add(new Setter(CheckBox.VerticalContentAlignmentProperty, VerticalAlignment.Center));
            resources[typeof(CheckBox)] = checkBoxStyle;
        }

        private static FrameworkElementFactory CreateComboRoot(
            FrameworkElementFactory toggleBtnFactory,
            SolidColorBrush dropdownBg, SolidColorBrush panelBorder)
        {
            var rootGrid = new FrameworkElementFactory(typeof(Grid));
            rootGrid.AppendChild(toggleBtnFactory);

            var contentSite = new FrameworkElementFactory(typeof(ContentPresenter), "ContentSite");
            contentSite.SetValue(UIElement.IsHitTestVisibleProperty, false);
            contentSite.SetValue(ContentPresenter.ContentProperty, new TemplateBindingExtension(ComboBox.SelectionBoxItemProperty));
            contentSite.SetValue(ContentPresenter.ContentTemplateProperty, new TemplateBindingExtension(ComboBox.SelectionBoxItemTemplateProperty));
            contentSite.SetValue(ContentPresenter.ContentTemplateSelectorProperty, new TemplateBindingExtension(ComboBox.ItemTemplateSelectorProperty));
            contentSite.SetValue(FrameworkElement.MarginProperty, new Thickness(8, 3, 25, 3));
            contentSite.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            contentSite.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
            rootGrid.AppendChild(contentSite);

            var popup = new FrameworkElementFactory(typeof(Popup), "Popup");
            popup.SetValue(Popup.PlacementProperty, System.Windows.Controls.Primitives.PlacementMode.Bottom);
            popup.SetBinding(Popup.IsOpenProperty, new System.Windows.Data.Binding("IsDropDownOpen")
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent)
            });
            popup.SetValue(Popup.AllowsTransparencyProperty, true);
            popup.SetValue(UIElement.FocusableProperty, false);
            popup.SetValue(Popup.PopupAnimationProperty, System.Windows.Controls.Primitives.PopupAnimation.Slide);
            popup.SetValue(Popup.SnapsToDevicePixelsProperty, true);

            var dropGrid = new FrameworkElementFactory(typeof(Grid), "DropDown");
            dropGrid.SetValue(FrameworkElement.MinWidthProperty, new TemplateBindingExtension(FrameworkElement.ActualWidthProperty));
            dropGrid.SetValue(FrameworkElement.MaxHeightProperty, new TemplateBindingExtension(ComboBox.MaxDropDownHeightProperty));
            dropGrid.SetValue(UIElement.SnapsToDevicePixelsProperty, true);

            var dropBorder = new FrameworkElementFactory(typeof(Border), "DropDownBorder");
            dropBorder.SetValue(Border.BackgroundProperty, dropdownBg);
            dropBorder.SetValue(Border.BorderBrushProperty, panelBorder);
            dropBorder.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            dropBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
            dropGrid.AppendChild(dropBorder);

            var scrollViewer = new FrameworkElementFactory(typeof(ScrollViewer));
            scrollViewer.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 6, 4, 6));
            scrollViewer.SetValue(UIElement.SnapsToDevicePixelsProperty, true);

            var itemsHost = new FrameworkElementFactory(typeof(StackPanel));
            itemsHost.SetValue(StackPanel.IsItemsHostProperty, true);
            itemsHost.SetValue(KeyboardNavigation.DirectionalNavigationProperty, KeyboardNavigationMode.Contained);
            scrollViewer.AppendChild(itemsHost);
            dropGrid.AppendChild(scrollViewer);

            popup.AppendChild(dropGrid);
            rootGrid.AppendChild(popup);

            return rootGrid;
        }

        /// <summary>
        /// 更新审批模式标签的 TextBlock 颜色。
        /// </summary>
        private void UpdateApprovalLabel(SolidColorBrush bg, SolidColorBrush textColor)
        {
            try
            {
                if (ApprovalModeLabel != null)
                {
                    ApprovalModeLabel.Foreground = textColor;
                }
            }
            catch { }
        }

        /// <summary>
        /// 更新添加上下文弹出菜单项的颜色。
        /// </summary>
        private void UpdatePopupMenuItems(bool isLight, SolidColorBrush bg, SolidColorBrush textColor)
        {
            try
            {
                var menuBg = isLight
                    ? new SolidColorBrush(Color.FromRgb(0xF5, 0xF5, 0xF5))
                    : new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x2D));
                var menuBorder = isLight
                    ? new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0xCC))
                    : new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55));

                var menuItems = new[] { AddActiveDocMenuItem, AddProjectFileMenuItem, AddAllFilesMenuItem,
                    AddSelectionMenuItem, AddDebugMenuItem };
                foreach (var item in menuItems)
                {
                    if (item != null)
                    {
                        item.Background = menuBg;
                        item.Foreground = textColor;
                    }
                }

                // Update the popup border
                if (AddContextPopup?.Child is Border popupBorder)
                {
                    popupBorder.Background = menuBg;
                    popupBorder.BorderBrush = menuBorder;
                }
            }
            catch { }
        }

        /// <summary>
        /// 更新 Skill/Agent 建议弹出框颜色。
        /// </summary>
        private void UpdateSuggestionPopups(bool isLight, SolidColorBrush bg, SolidColorBrush border, SolidColorBrush textColor)
        {
            try
            {
                var mutedColor = isLight
                    ? new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88))
                    : new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88));
                var listTextColor = isLight
                    ? new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33))
                    : new SolidColorBrush(Color.FromRgb(0xD4, 0xD4, 0xD4));
                var listSubColor = isLight
                    ? new SolidColorBrush(Color.FromRgb(0x66, 0x66, 0x66))
                    : new SolidColorBrush(Color.FromRgb(0xC8, 0xC8, 0xC8));

                // Skill popup
                UpdatePopupBorder(SkillSuggestionPopup, bg, border);
                if (SkillPopupTitle != null) SkillPopupTitle.Foreground = mutedColor;
                if (SkillSuggestionListBox != null) SkillSuggestionListBox.Foreground = listTextColor;

                // Agent popup
                UpdatePopupBorder(AgentSuggestionPopup, bg, border);
                if (AgentPopupTitle != null) AgentPopupTitle.Foreground = mutedColor;
                if (AgentSuggestionListBox != null) AgentSuggestionListBox.Foreground = listTextColor;
            }
            catch { }
        }

        private static void UpdatePopupBorder(Popup? popup, SolidColorBrush bg, SolidColorBrush border)
        {
            if (popup?.Child is Border popupBorder)
            {
                popupBorder.Background = bg;
                popupBorder.BorderBrush = border;
            }
        }

        /// <summary>更新历史会话浮层、透明按钮和 ToolTip 的主题画刷。</summary>
        private void UpdateChromeThemeBrushes(bool isLight)
        {
            SetResourceBrush("HistoryScrollTrackBrush",
                isLight ? Color.FromRgb(0xF3, 0xF3, 0xF3) : Color.FromRgb(0x1E, 0x1E, 0x1E));
            SetResourceBrush("HistoryScrollThumbBrush",
                isLight ? Color.FromRgb(0xC8, 0xC8, 0xC8) : Color.FromRgb(0x55, 0x55, 0x55));
            SetResourceBrush("HistoryScrollThumbHoverBrush",
                isLight ? Color.FromRgb(0xA8, 0xA8, 0xA8) : Color.FromRgb(0x77, 0x77, 0x77));
            SetResourceBrush("HistoryItemHoverBrush",
                isLight ? Color.FromRgb(0xE5, 0xF1, 0xFB) : Color.FromRgb(0x3C, 0x3C, 0x3C));
            SetResourceBrush("HistoryItemSelectedBrush",
                isLight ? Color.FromRgb(0xCC, 0xE8, 0xFF) : Color.FromRgb(0x26, 0x4F, 0x78));
            SetResourceBrush("TransparentButtonHoverBrush",
                isLight ? Color.FromRgb(0xE5, 0xF1, 0xFB) : Color.FromRgb(0x3C, 0x3C, 0x3C));
            SetResourceBrush("TransparentButtonPressedBrush",
                isLight ? Color.FromRgb(0xCC, 0xE8, 0xFF) : Color.FromRgb(0x50, 0x50, 0x50));
            SetResourceBrush("ToolTipBackgroundBrush",
                isLight ? Color.FromRgb(0xFF, 0xFF, 0xFF) : Color.FromRgb(0x2D, 0x2D, 0x2D));
            SetResourceBrush("ToolTipForegroundBrush",
                isLight ? Color.FromRgb(0x33, 0x33, 0x33) : Color.FromRgb(0xF0, 0xF0, 0xF0));
            SetResourceBrush("ToolTipBorderBrush",
                isLight ? Color.FromRgb(0xC8, 0xC8, 0xC8) : Color.FromRgb(0x55, 0x55, 0x55));
            // 浮层内的就地编辑框（标题/分组/标签）在 DataTemplate 里拿不到控件引用，
            // 统一走资源键，由 XAML 侧 DynamicResource 绑定。
            SetResourceBrush("HistoryEditorBackgroundBrush",
                isLight ? Color.FromRgb(0xF5, 0xF5, 0xF5) : Color.FromRgb(0x2D, 0x2D, 0x2D));
            SetResourceBrush("HistoryEditorForegroundBrush",
                isLight ? Color.FromRgb(0x33, 0x33, 0x33) : Color.FromRgb(0xD4, 0xD4, 0xD4));
            SetResourceBrush("HistoryEditorBorderBrush",
                isLight ? Color.FromRgb(0xD0, 0xD0, 0xD0) : Color.FromRgb(0x3F, 0x3F, 0x46));
            // 历史浮层右键菜单（ContextMenu / MenuItem / Separator）主题画刷：
            // 打开前由 ApplyHistoryMenuTheme 复制进 menu.Resources，确保跨 Popup 根也能解析。
            SetResourceBrush("HistoryMenuBackgroundBrush",
                isLight ? Color.FromRgb(0xF5, 0xF5, 0xF5) : Color.FromRgb(0x2D, 0x2D, 0x2D));
            SetResourceBrush("HistoryMenuForegroundBrush",
                isLight ? Color.FromRgb(0x33, 0x33, 0x33) : Color.FromRgb(0xD4, 0xD4, 0xD4));
            SetResourceBrush("HistoryMenuBorderBrush",
                isLight ? Color.FromRgb(0xCC, 0xCC, 0xCC) : Color.FromRgb(0x3F, 0x3F, 0x46));
            SetResourceBrush("HistoryMenuItemHoverBrush",
                isLight ? Color.FromRgb(0xE5, 0xF1, 0xFB) : Color.FromRgb(0x3C, 0x3C, 0x3C));
            SetResourceBrush("HistoryMenuSeparatorBrush",
                isLight ? Color.FromRgb(0xD0, 0xD0, 0xD0) : Color.FromRgb(0x45, 0x45, 0x45));
            SetResourceBrush("HistoryMenuDisabledForegroundBrush",
                isLight ? Color.FromRgb(0xA0, 0xA0, 0xA0) : Color.FromRgb(0x6D, 0x6D, 0x6D));
            // 文件改动列表（ChangeFileListBox 条目模板与汇总行）：
            // 条目模板里写死颜色会盖掉列表的继承前景，浅色主题下文件名几乎不可见，统一改走资源键。
            SetResourceBrush("ChangeSummaryFileForegroundBrush",
                isLight ? Color.FromRgb(0x33, 0x33, 0x33) : Color.FromRgb(0xD4, 0xD4, 0xD4));
            SetResourceBrush("ChangeSummaryItemHoverBrush",
                isLight ? Color.FromRgb(0xE5, 0xF1, 0xFB) : Color.FromRgb(0x3C, 0x3C, 0x3C));
            SetResourceBrush("ChangeSummaryAddedBrush",
                isLight ? Color.FromRgb(0x2E, 0xA8, 0x7A) : Color.FromRgb(0x4E, 0xC9, 0xB0));
            SetResourceBrush("ChangeSummaryRemovedBrush",
                isLight ? Color.FromRgb(0xC0, 0x40, 0x40) : Color.FromRgb(0xE0, 0x78, 0x78));
        }

        /// <summary>用新画刷替换动态资源，确保已展开的弹出层立即刷新。</summary>
        private void SetResourceBrush(string key, Color color)
        {
            Resources[key] = new SolidColorBrush(color);
        }

        /// <summary>
        /// 启动时初始化应用当前主题（WPF 颜色 + WebView2 重载）。
        /// 在 WebView2 就绪后调用，确保 WebView2 内容使用正确的 CSS。
        /// </summary>
        internal void ApplyInitialTheme()
        {
            try
            {
                Microsoft.VisualStudio.Shell.ThreadHelper.ThrowIfNotOnUIThread();
                bool isLight = _themeService.IsLight;
                Logger.Info($"[Theme] ApplyInitialTheme: IsLight={isLight}");

                // 应用 WPF 颜色
                ApplyWpfTheme(isLight);

                // 如果 WebView2 已就绪且有消息，重载以应用正确 CSS
                if (ChatWebView?.CoreWebView2 != null && _messages.Count > 0)
                {
                    NavigateBrowserToInitialPage(ChatWebView.CoreWebView2);
                    Logger.Info("[Theme] ApplyInitialTheme: WebView2 reloaded");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Theme] ApplyInitialTheme error: {ex.Message}");
            }
        }

        /// <summary>
        /// 主题变更后重新加载 WebView2 内容。
        /// 如果 WebView 已就绪且有消息，则重新渲染当前窗口中的消息。
        /// </summary>
        private async Task ReloadWebViewForThemeAsync()
        {
            try
            {
                if (ChatWebView?.CoreWebView2 == null) return;
                if (_messages.Count == 0) return;

                if (await TryApplyWebViewThemeInPlaceAsync())
                {
                    Logger.Info("[Theme] WebView2 CSS updated in place");
                    return;
                }

                // ── 重置页面就绪标志，等待新页面加载完成后再重建面板 ──
                _pageReady = false;

                // ── 清除已创建面板 ID 缓存：NavigateToString 会清空 DOM，
                // 重建时 _createdPlanIds 中残留的旧 ID 会阻止面板重新创建 ──
                lock (_lock) { _createdPlanIds.Clear(); }

                // 统一安全导航；超出 NavigateToString 限制时改为页面就绪后分块注入消息
                NavigateBrowserToInitialPage(ChatWebView.CoreWebView2);
                Logger.Info("[Theme] WebView2 reloaded with new theme");

                // ── 页面刷新后重建持久化任务面板和 Handoff 按钮 ──
                _ = RebuildPanelsWhenPageReadyAsync();
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Theme] Failed to reload WebView2: {ex.Message}");
            }
        }

        /// <summary>
        /// 普通聊天页原地替换 CSS。动态卡片或 Mermaid 存在时返回 false，
        /// 由调用方走完整页面重建，避免只换一半主题。
        /// </summary>
        private async Task<bool> TryApplyWebViewThemeInPlaceAsync()
        {
            try
            {
                var core = ChatWebView?.CoreWebView2;
                if (core == null || !_pageReady)
                    return false;

                string script = ChatHtmlService.BuildApplyThemeInPlaceJs(
                    ThemeService.Instance.PageCss,
                    ThemeService.Instance.IsLight);
                string result = await core.ExecuteScriptAsync(script);
                return string.Equals(result, "true", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                Logger.Debug($"[Theme] 原地更新 WebView CSS 失败: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 语言变更后重新加载 WebView2 内容。
        /// <para>
        /// 必要性：聊天页的 HTML/JS 由 C# 一次性生成并注入 DOM，属于已固化的产物。
        /// 其中的按钮标签（重试/复制/加载更早消息）、联网搜索卡片、审批卡、任务面板等
        /// 文案不会随语言切换自动更新，必须整页重建。
        /// </para>
        /// <para>与 <see cref="ReloadWebViewForTheme"/> 同为整页重建，流程一致。</para>
        /// </summary>
        private void ReloadWebViewForLanguage()
        {
            try
            {
                if (ChatWebView?.CoreWebView2 == null) return;
                if (_messages.Count == 0) return;

                _pageReady = false;

                // NavigateToString 会清空 DOM；残留的旧面板 ID 会阻止面板重新创建
                lock (_lock) { _createdPlanIds.Clear(); }

                NavigateBrowserToInitialPage(ChatWebView.CoreWebView2);
                Logger.Info($"[I18n] WebView2 已按语言重建页面: {LocalizationService.Instance.CurrentLanguage}");

                // 页面刷新后重建持久化任务面板与 Handoff 按钮
                _ = RebuildPanelsWhenPageReadyAsync();
            }
            catch (Exception ex)
            {
                Logger.Warn($"[I18n] 按语言重建 WebView2 页面失败: {ex.Message}");
            }
        }

        #endregion
    }
}
