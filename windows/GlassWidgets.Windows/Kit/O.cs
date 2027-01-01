using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;

namespace GlassWidgets.Windows;

/// <summary>The pieces of the app's normal windows: options, accounts and settings. (Widgets use W.)</summary>
internal static class O
{
    public static readonly Brush Page = Ui.Hex("#1C1C1E"), Card = Ui.White(0.055), Line = Ui.White(0.1), Control = Ui.White(0.11), Good = Ui.Hex("#6FD08C"), LinkColor = Ui.Hex("#6CB4FF");

    /// <summary>Dark versions of the standard controls, for any window of the app.</summary>
    public static readonly ResourceDictionary Theme = (ResourceDictionary)XamlReader.Parse("""
        <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Style x:Key="Focus"><Setter Property="Control.Template"><Setter.Value><ControlTemplate><Rectangle Margin="-2" RadiusX="7" RadiusY="7" Stroke="#8CC6FF" StrokeThickness="1.5"/></ControlTemplate></Setter.Value></Setter></Style>
          <Style x:Key="Switch" TargetType="CheckBox">
            <Setter Property="FocusVisualStyle" Value="{StaticResource Focus}"/><Setter Property="Cursor" Value="Hand"/>
            <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="CheckBox">
              <Border x:Name="t" Width="36" Height="20" CornerRadius="10" Background="#30FFFFFF"><Ellipse x:Name="k" Width="14" Height="14" Fill="#E6FFFFFF" HorizontalAlignment="Left" Margin="3,0"/></Border>
              <ControlTemplate.Triggers>
                <Trigger Property="IsChecked" Value="True"><Setter TargetName="t" Property="Background" Value="#F2FFFFFF"/><Setter TargetName="k" Property="HorizontalAlignment" Value="Right"/><Setter TargetName="k" Property="Fill" Value="#1C1C1E"/></Trigger>
                <Trigger Property="IsEnabled" Value="False"><Setter Property="Opacity" Value="0.4"/></Trigger>
              </ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
          </Style>
          <Style TargetType="ComboBoxItem">
            <Setter Property="Foreground" Value="White"/><Setter Property="FontSize" Value="13"/>
            <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="ComboBoxItem"><Border x:Name="b" CornerRadius="5" Padding="9,6" Background="Transparent"><ContentPresenter/></Border>
              <ControlTemplate.Triggers><Trigger Property="IsHighlighted" Value="True"><Setter TargetName="b" Property="Background" Value="#24FFFFFF"/></Trigger></ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
          </Style>
          <Style TargetType="ComboBox">
            <Setter Property="Foreground" Value="White"/><Setter Property="FontSize" Value="13"/><Setter Property="MinHeight" Value="30"/><Setter Property="FocusVisualStyle" Value="{StaticResource Focus}"/>
            <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="ComboBox"><Grid>
              <ToggleButton Focusable="False" ClickMode="Press" IsChecked="{Binding IsDropDownOpen, RelativeSource={RelativeSource TemplatedParent}, Mode=TwoWay}">
                <ToggleButton.Template><ControlTemplate TargetType="ToggleButton"><Border CornerRadius="7" Background="#1CFFFFFF"><TextBlock Text="&#xE70D;" FontFamily="Segoe Fluent Icons, Segoe MDL2 Assets" FontSize="10" Foreground="#99FFFFFF" HorizontalAlignment="Right" VerticalAlignment="Center" Margin="0,0,10,0"/></Border></ControlTemplate></ToggleButton.Template>
              </ToggleButton>
              <ContentPresenter Content="{TemplateBinding SelectionBoxItem}" Margin="10,0,28,0" VerticalAlignment="Center" IsHitTestVisible="False"/>
              <Popup x:Name="PART_Popup" IsOpen="{TemplateBinding IsDropDownOpen}" AllowsTransparency="True" Placement="Bottom" Focusable="False">
                <Border Background="#2C2C2F" BorderBrush="#33FFFFFF" BorderThickness="1" CornerRadius="9" Padding="4" Margin="0,4,0,0" MinWidth="{TemplateBinding ActualWidth}" MaxHeight="320"><ScrollViewer VerticalScrollBarVisibility="Auto"><ItemsPresenter/></ScrollViewer></Border>
              </Popup></Grid></ControlTemplate></Setter.Value></Setter>
          </Style>
          <Style TargetType="ScrollBar">
            <Setter Property="Width" Value="10"/><Setter Property="Background" Value="Transparent"/>
            <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="ScrollBar"><Track x:Name="PART_Track" IsDirectionReversed="True"><Track.Thumb><Thumb><Thumb.Template><ControlTemplate TargetType="Thumb"><Border CornerRadius="3" Margin="2" Background="#40FFFFFF"/></ControlTemplate></Thumb.Template></Thumb></Track.Thumb></Track></ControlTemplate></Setter.Value></Setter>
          </Style>
          <Style TargetType="Slider">
            <Setter Property="FocusVisualStyle" Value="{StaticResource Focus}"/><Setter Property="Height" Value="22"/>
            <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="Slider"><Grid Background="Transparent">
              <Border Height="4" CornerRadius="2" Background="#30FFFFFF" VerticalAlignment="Center"/>
              <Track x:Name="PART_Track">
                <Track.DecreaseRepeatButton><RepeatButton Command="{x:Static Slider.DecreaseLarge}" Focusable="False"><RepeatButton.Template><ControlTemplate TargetType="RepeatButton"><Grid Background="Transparent"><Border Height="4" CornerRadius="2" Background="#D9FFFFFF" VerticalAlignment="Center"/></Grid></ControlTemplate></RepeatButton.Template></RepeatButton></Track.DecreaseRepeatButton>
                <Track.Thumb><Thumb><Thumb.Template><ControlTemplate TargetType="Thumb"><Ellipse Width="16" Height="16" Fill="White"/></ControlTemplate></Thumb.Template></Thumb></Track.Thumb>
                <Track.IncreaseRepeatButton><RepeatButton Command="{x:Static Slider.IncreaseLarge}" Focusable="False"><RepeatButton.Template><ControlTemplate TargetType="RepeatButton"><Border Background="Transparent"/></ControlTemplate></RepeatButton.Template></RepeatButton></Track.IncreaseRepeatButton>
              </Track></Grid></ControlTemplate></Setter.Value></Setter>
          </Style>
          <Style TargetType="ContextMenu">
            <Setter Property="Foreground" Value="White"/><Setter Property="FontSize" Value="13"/>
            <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="ContextMenu"><Border Background="#2C2C2F" BorderBrush="#33FFFFFF" BorderThickness="1" CornerRadius="9" Padding="4"><ScrollViewer MaxHeight="440" VerticalScrollBarVisibility="Auto"><ItemsPresenter/></ScrollViewer></Border></ControlTemplate></Setter.Value></Setter>
          </Style>
          <Style TargetType="MenuItem">
            <Setter Property="Foreground" Value="White"/>
            <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="MenuItem"><Border x:Name="b" CornerRadius="5" Padding="10,6,22,6" Background="Transparent"><ContentPresenter ContentSource="Header" RecognizesAccessKey="False"/></Border>
              <ControlTemplate.Triggers><Trigger Property="IsHighlighted" Value="True"><Setter TargetName="b" Property="Background" Value="#24FFFFFF"/></Trigger><Trigger Property="IsEnabled" Value="False"><Setter Property="Opacity" Value="0.4"/></Trigger></ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
          </Style>
          <Style x:Key="{x:Static MenuItem.SeparatorStyleKey}" TargetType="Separator"><Setter Property="Template"><Setter.Value><ControlTemplate TargetType="Separator"><Border Height="1" Margin="8,4" Background="#22FFFFFF"/></ControlTemplate></Setter.Value></Setter></Style>
        </ResourceDictionary>
        """);

    // ---- Words

    public static TextBlock Title(string t) => Ui.Text(t, 15, null, FontWeights.SemiBold);
    public static TextBlock Text(string t, double size = 12.5, Brush? color = null)
    {
        var b = Ui.Text(t, size, color ?? Ui.White(0.68));
        b.TextWrapping = TextWrapping.Wrap;
        b.TextTrimming = TextTrimming.None;
        b.LineHeight = size * 1.42;
        return b;
    }
    /// <summary>A quiet line under a control.</summary>
    public static TextBlock Note(string t) => Text(t, 11.5, Ui.White(0.5));
    public static StackPanel Stack(params UIElement?[] children) => W.Stack(12, children);

    // ---- Controls

    public static Button Button(string title, Action onClick, bool primary = false, bool enabled = true)
    {
        var b = W.Flat(Ui.Text(title, 12.5, primary ? Ui.Ink : Ui.Primary, FontWeights.SemiBold), onClick, title);
        b.Background = primary ? Ui.White(0.92) : Control;
        b.Padding = new Thickness(13, 0, 13, 1);
        b.Height = 28;
        b.HorizontalAlignment = HorizontalAlignment.Left;
        b.VerticalAlignment = VerticalAlignment.Center;
        b.IsEnabled = enabled;
        b.FocusVisualStyle = (Style)Theme["Focus"];
        return b;
    }

    /// <summary>Words that open a page or do something.</summary>
    public static Button Link(string title, Action onClick)
    {
        var b = W.Flat(Ui.Text(title, 12.5, LinkColor), onClick, title);
        b.HorizontalAlignment = HorizontalAlignment.Left;
        b.FocusVisualStyle = (Style)Theme["Focus"];
        return b;
    }

    public static CheckBox Switch(bool on, Action<bool> set, string name)
    {
        var c = new SwitchBox(set) { IsChecked = on, Style = (Style)Theme["Switch"], VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(c, name);
        return c;
    }

    /// <summary>Tells when the person flips it. A screen reader's Toggle never raises Click, but it comes through OnToggle like the mouse and the space bar do; setting IsChecked from code doesn't.</summary>
    private sealed class SwitchBox(Action<bool> set) : CheckBox
    {
        protected override void OnToggle()
        {
            base.OnToggle();
            set(IsChecked == true);
        }
    }

    /// <summary>A switch with its words on the left.</summary>
    public static UIElement Toggle(string title, bool on, Action<bool> set, string? detail = null) => Setting(title, detail, Switch(on, set, title));

    /// <summary>A line with words on the left and any control on the right.</summary>
    public static UIElement Setting(string title, string? detail, UIElement control)
    {
        var t = Ui.Text(title, 13);
        t.TextWrapping = TextWrapping.Wrap;
        var words = W.Stack(2, t, detail == null ? null : Note(detail));
        words.VerticalAlignment = VerticalAlignment.Center;
        return W.Split(words, control);
    }

    public static ComboBox Choice<T>(IEnumerable<(T Value, string Title)> options, T chosen, Action<T> pick, string name)
    {
        var list = options.ToList();
        var c = new ComboBox { ItemsSource = list.Select(o => o.Title).ToList(), SelectedIndex = list.FindIndex(o => Equals(o.Value, chosen)), MinWidth = 120, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(c, name);
        c.SelectionChanged += (_, _) => { if (c.SelectedIndex >= 0) pick(list[c.SelectedIndex].Value); };
        return c;
    }

    /// <summary>A labeled menu: "Look ahead [7 days]".</summary>
    public static UIElement Pick<T>(string title, IEnumerable<(T Value, string Title)> options, T chosen, Action<T> pick, string? detail = null) => Setting(title, detail, Choice(options, chosen, pick, title));

    public static TextBox Field(string placeholder, string text = "", Action<string>? onChange = null, Action<string>? onEnter = null)
    {
        var f = W.Field(placeholder, onEnter, text);
        f.BorderThickness = new Thickness(0);
        f.Background = Control;
        f.FontSize = 13;
        f.MinHeight = 30;
        f.VerticalContentAlignment = VerticalAlignment.Center;
        f.Padding = new Thickness(8, 5, 8, 5);
        f.Template = Boxed;
        if (onChange != null) f.TextChanged += (_, _) => onChange(f.Text);
        return f;
    }

    /// <summary>For keys: shows dots. Read it with .Password.</summary>
    public static PasswordBox Secret(string name)
    {
        var p = new PasswordBox { Background = Control, Foreground = Ui.Primary, CaretBrush = Ui.Primary, BorderThickness = new Thickness(0), FontSize = 13, MinHeight = 30, Padding = new Thickness(6, 5, 6, 5), VerticalContentAlignment = VerticalAlignment.Center };
        p.Template = BoxedSecret;
        AutomationProperties.SetName(p, name);
        return p;
    }

    private static readonly ControlTemplate Boxed = (ControlTemplate)XamlReader.Parse("""
        <ControlTemplate TargetType="TextBox" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Border x:Name="box" CornerRadius="7" Background="{TemplateBinding Background}" BorderThickness="1" BorderBrush="Transparent"><Grid>
            <TextBlock x:Name="hint" Text="{Binding Tag, RelativeSource={RelativeSource TemplatedParent}}" Foreground="#73FFFFFF" Margin="10,0" VerticalAlignment="Center" TextTrimming="CharacterEllipsis" Visibility="Collapsed" IsHitTestVisible="False"/>
            <ScrollViewer x:Name="PART_ContentHost" Margin="{TemplateBinding Padding}" VerticalAlignment="Center" Focusable="False"/></Grid></Border>
          <ControlTemplate.Triggers><Trigger Property="Text" Value=""><Setter TargetName="hint" Property="Visibility" Value="Visible"/></Trigger><Trigger Property="IsKeyboardFocused" Value="True"><Setter TargetName="box" Property="BorderBrush" Value="#66FFFFFF"/></Trigger></ControlTemplate.Triggers>
        </ControlTemplate>
        """);

    private static readonly ControlTemplate BoxedSecret = (ControlTemplate)XamlReader.Parse("""
        <ControlTemplate TargetType="PasswordBox" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Border x:Name="box" CornerRadius="7" Background="{TemplateBinding Background}" BorderThickness="1" BorderBrush="Transparent">
            <ScrollViewer x:Name="PART_ContentHost" Margin="{TemplateBinding Padding}" VerticalAlignment="Center" Focusable="False"/></Border>
          <ControlTemplate.Triggers><Trigger Property="IsKeyboardFocused" Value="True"><Setter TargetName="box" Property="BorderBrush" Value="#66FFFFFF"/></Trigger></ControlTemplate.Triggers>
        </ControlTemplate>
        """);

    // ---- Cards

    public static Border CardOf(UIElement content, double padding = 16) =>
        new() { Child = content, Background = Card, BorderBrush = Ui.White(0.07), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(padding) };

    /// <summary>"Connected", "Signed out": a small colored pill. Null tone is neutral.</summary>
    public static Border Pill(string text, bool? good = null)
    {
        var color = good switch { true => Good, false => Ui.Alert, _ => Ui.Secondary };
        return new Capsule { Child = W.Line(6, W.Dot(color, 6), Ui.Text(text, 11.5, color, FontWeights.SemiBold)), Background = Ui.White(0.07), Padding = new Thickness(9, 3, 10, 4), VerticalAlignment = VerticalAlignment.Center };
    }
}

/// <summary>A card on the Accounts page. Found by itself; give it a parameterless constructor. Build is called whenever Changed is
/// raised (or a key changes), so keep what someone is typing in fields of the card, not in what Build makes.</summary>
internal interface IAccountCard
{
    /// <summary>Lower comes first. AI sign-ins are 10, school is 20, keys come after 100.</summary>
    int Order { get; }
    event Action? Changed;
    UIElement Build();
}

/// <summary>A small window with one widget's own settings, from its right-click menu or the gear on its card.</summary>
internal static class OptionsWindow
{
    private static Window? _open;

    public static void Show(Feature feature)
    {
        if (feature.Options == null) return;
        _open?.Close();
        var w = _open = Make($"{feature.Spec.Title} options",
            new ScrollViewer { Content = Content(feature), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, MaxHeight = SystemParameters.WorkArea.Height - 60 });      // long ones scroll on a small screen
        w.SizeToContent = SizeToContent.WidthAndHeight;
        w.ResizeMode = ResizeMode.NoResize;
        w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        w.Closed += (_, _) => { if (_open == w) _open = null; };
        w.Show();
        w.Activate();
    }

    /// <summary>Redraws itself when the widget's data changes, unless someone is typing in it.</summary>
    public static FrameworkElement Content(Feature feature)
    {
        var holder = new ContentControl { Focusable = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var box = new Border { Child = holder, Width = 360, Padding = new Thickness(18), Background = O.Page };
        void Fill()
        {
            // Not under someone who is typing, has a menu open or is in the middle of a click.
            if (holder.IsKeyboardFocusWithin && Keyboard.FocusedElement is TextBox or PasswordBox or ComboBoxItem or ComboBox { IsDropDownOpen: true }) return;
            if (Mouse.Captured is Visual held && holder.IsAncestorOf(held)) return;
            // Nor under half-typed text that's waiting while the person is in another app.
            if (Window.GetWindow(holder) is { IsActive: false } w && FocusManager.GetFocusedElement(w) is Visual at and (TextBox { Text.Length: > 0 } or PasswordBox { Password.Length: > 0 }) && holder.IsAncestorOf(at)) return;
            holder.Content = feature.Options!();
        }
        box.Loaded += (_, _) => feature.Shared.Changed += Fill;
        box.Unloaded += (_, _) => feature.Shared.Changed -= Fill;
        Fill();
        return box;
    }

    /// <summary>A normal dark window of the app.</summary>
    public static Window Make(string title, UIElement content)
    {
        var w = new Window { Title = title, Content = content, Background = O.Page, Foreground = Brushes.White, FontFamily = Ui.Font, UseLayoutRounding = true };
        w.SourceInitialized += (_, _) => Native.DarkTitleBar(new System.Windows.Interop.WindowInteropHelper(w).Handle);
        return w;
    }
}
