using System;
using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace CamHeight;

public class MainWindow : Window
{
	private const float MinValue = 20f;
	private const float MaxValue = 80f;
	private readonly MemoryHook _hook = new();
	private readonly DispatcherTimer _statusTimer;
	private readonly DispatcherTimer _freezeTimer;
	private bool _applied;
	private bool _reapplyBusy;
	private int _reapplyCooldown;
	private int _mapStableCount;
	private float _currentValue = 55f;

	internal TextBlock StatusText = null!;
	internal TextBox ValueInput = null!;
	internal TextBlock ValidationText = null!;
	internal Button ApplyBtn = null!;
	internal Button DisableBtn = null!;

	private static readonly SolidColorBrush PageBrush = Brush("#171717");
	private static readonly SolidColorBrush CardBrush = Brush("#202020");
	private static readonly SolidColorBrush SurfaceBrush = Brush("#2A2A2C");
	private static readonly SolidColorBrush AccentBrush = Brush("#F2F2F2");
	private static readonly SolidColorBrush TextBrush = Brush("#F5F5F7");
	private static readonly SolidColorBrush MutedBrush = Brush("#A1A1A6");
	private static readonly SolidColorBrush UiBorderBrush = Brush("#3A3A3C");
	private static readonly SolidColorBrush ErrorBrush = Brush("#FF6961");

	public MainWindow()
	{
		BuildUi();
		_statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
		_statusTimer.Tick += (_, _) => SafeRun(RefreshStatus);
		_statusTimer.Start();
		_freezeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
		_freezeTimer.Tick += (_, _) => SafeRun(OnMaintainTick);
		SafeRun(RefreshStatus);
		Loaded += (_, _) => { ValueInput.Focus(); ValueInput.SelectAll(); };
		if (!IsRunAsAdmin())
			MessageBox.Show("Run as Administrator required.", "Cam Height", MessageBoxButton.OK, MessageBoxImage.Exclamation);
	}

	private void BuildUi()
	{
		Title = "ACD  HoN Reborn";
		Width = 540;
		Height = 570;
		MinWidth = 500;
		MinHeight = 540;
		WindowStartupLocation = WindowStartupLocation.CenterScreen;
		WindowStyle = WindowStyle.None;
		AllowsTransparency = true;
		ResizeMode = ResizeMode.CanResizeWithGrip;
		Background = Brushes.Transparent;
		Foreground = TextBrush;
		FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");

		var shell = new Border
		{
			Background = PageBrush,
			BorderBrush = UiBorderBrush,
			BorderThickness = new Thickness(1),
			CornerRadius = new CornerRadius(18),
			Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 32, ShadowDepth = 8, Opacity = 0.45 }
		};
		var root = new Grid { Margin = new Thickness(30, 18, 30, 28) };
		root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(40) });
		root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		root.RowDefinitions.Add(new RowDefinition());
		root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

		var titleBar = new Grid { Background = Brushes.Transparent, Cursor = Cursors.Arrow };
		titleBar.MouseLeftButtonDown += (_, e) =>
		{
			if (e.ClickCount == 2) WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
			else DragMove();
		};
		var trafficLights = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0) };
		trafficLights.Children.Add(CreateWindowDot("#FF5F57", "Close", () => Close()));
		trafficLights.Children.Add(CreateWindowDot("#FEBC2E", "Minimize", () => WindowState = WindowState.Minimized));
		trafficLights.Children.Add(CreateWindowDot("#28C840", "Zoom", () => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized));
		titleBar.Children.Add(trafficLights);
		titleBar.Children.Add(new TextBlock { Text = "ACD HoN Reborn by.0x4a4a78", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = MutedBrush, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top });
		root.Children.Add(titleBar);

		var brand = new StackPanel { Margin = new Thickness(2, 8, 0, 22) };
		brand.Children.Add(new TextBlock { Text = "ACD HoN Reborn", FontSize = 30, FontWeight = FontWeights.SemiBold, Foreground = TextBrush });
		brand.Children.Add(new TextBlock { Text = "โปรแกรมแจกฟรีห้ามขายเด็ดขาด.", FontSize = 13, Foreground = MutedBrush, Margin = new Thickness(0, 6, 0, 0) });
		Grid.SetRow(brand, 1);
		root.Children.Add(brand);

		var statusBorder = new Border { Background = SurfaceBrush, BorderBrush = UiBorderBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 16) };
		StatusText = new TextBlock { Text = "Waiting for juvio...", FontSize = 13, Foreground = MutedBrush };
		statusBorder.Child = StatusText;
		Grid.SetRow(statusBorder, 2);
		root.Children.Add(statusBorder);

		var card = new Border { Background = CardBrush, BorderBrush = UiBorderBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(20), Padding = new Thickness(24), Margin = new Thickness(0, 0, 0, 18) };
		var editor = new StackPanel();
		editor.Children.Add(new TextBlock { Text = "ปรับแต่งมุมมอง", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = TextBrush });
		editor.Children.Add(new TextBlock { Text = "ปรับได้ตามใจชอบระหว่าง 20-80", FontSize = 12, Foreground = MutedBrush, Margin = new Thickness(0, 5, 0, 16) });

		var inputRow = new Grid();
		inputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
		inputRow.ColumnDefinitions.Add(new ColumnDefinition());
		inputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
		var minus = CreateButton("−", SurfaceBrush, TextBrush, 42);
		minus.Click += (_, _) => StepValue(-1);
		inputRow.Children.Add(minus);
		ValueInput = new TextBox
		{
			Text = _currentValue.ToString("0.##", CultureInfo.InvariantCulture), Height = 64, Margin = new Thickness(10, 0, 10, 0), Padding = new Thickness(8, 5, 8, 5),
			FontSize = 32, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
			Foreground = TextBrush, Background = PageBrush, BorderBrush = AccentBrush, BorderThickness = new Thickness(2), CaretBrush = AccentBrush
		};
		ValueInput.TextChanged += (_, _) => ValidateInput();
		ValueInput.KeyDown += (_, e) => { if (e.Key == Key.Enter) { ApplyCurrentValue(); e.Handled = true; } };
		Grid.SetColumn(ValueInput, 1);
		inputRow.Children.Add(ValueInput);
		var plus = CreateButton("+", SurfaceBrush, TextBrush, 42);
		plus.Click += (_, _) => StepValue(1);
		Grid.SetColumn(plus, 2);
		inputRow.Children.Add(plus);
		editor.Children.Add(inputRow);

		ValidationText = new TextBlock { Text = "Allowed range: 20–80", FontSize = 12, Foreground = MutedBrush, Margin = new Thickness(2, 9, 0, 2) };
		editor.Children.Add(ValidationText);
		card.Child = editor;
		Grid.SetRow(card, 3);
		root.Children.Add(card);

		var actions = new Grid();
		actions.ColumnDefinitions.Add(new ColumnDefinition());
		actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
		actions.ColumnDefinitions.Add(new ColumnDefinition());
		ApplyBtn = CreateButton("Apply value", SurfaceBrush, TextBrush, 44);
		ApplyBtn.FontWeight = FontWeights.Bold;
		ApplyBtn.Click += (_, _) => ApplyCurrentValue();
		actions.Children.Add(ApplyBtn);
		DisableBtn = CreateButton("ปิดใช้งาน", SurfaceBrush, TextBrush, 44);
		DisableBtn.IsEnabled = false;
		DisableBtn.Click += DisableBtn_Click;
		Grid.SetColumn(DisableBtn, 2);
		actions.Children.Add(DisableBtn);
		Grid.SetRow(actions, 4);
		root.Children.Add(actions);
		shell.Child = root;
		Content = shell;
	}

	private static FrameworkElement CreateWindowDot(string color, string tooltip, Action action)
	{
		var dot = new Ellipse { Width = 13, Height = 13, Fill = Brush(color), Margin = new Thickness(0, 0, 9, 0), Cursor = Cursors.Hand, ToolTip = tooltip };
		dot.MouseLeftButtonDown += (_, e) => { e.Handled = true; action(); };
		return dot;
	}

	private static Button CreateButton(string text, Brush background, Brush foreground, double height)
	{
		var border = new FrameworkElementFactory(typeof(Border), "ButtonBorder");
		border.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
		border.SetBinding(Border.BackgroundProperty, new Binding(nameof(Control.Background)) { RelativeSource = RelativeSource.TemplatedParent });
		border.SetBinding(Border.BorderBrushProperty, new Binding(nameof(Control.BorderBrush)) { RelativeSource = RelativeSource.TemplatedParent });
		border.SetBinding(Border.BorderThicknessProperty, new Binding(nameof(Control.BorderThickness)) { RelativeSource = RelativeSource.TemplatedParent });
		var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
		presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
		presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
		presenter.SetBinding(ContentPresenter.ContentProperty, new Binding(nameof(ContentControl.Content)) { RelativeSource = RelativeSource.TemplatedParent });
		border.AppendChild(presenter);

		var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
		var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
		hover.Setters.Add(new Setter(Border.BorderBrushProperty, Brushes.White, "ButtonBorder"));
		hover.Setters.Add(new Setter(Border.BackgroundProperty, Brush("#38383A"), "ButtonBorder"));
		template.Triggers.Add(hover);
		var focused = new Trigger { Property = IsKeyboardFocusedProperty, Value = true };
		focused.Setters.Add(new Setter(Border.BorderBrushProperty, Brushes.White, "ButtonBorder"));
		template.Triggers.Add(focused);
		var pressed = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
		pressed.Setters.Add(new Setter(Border.BackgroundProperty, Brush("#444446"), "ButtonBorder"));
		template.Triggers.Add(pressed);

		return new Button
		{
			Content = text,
			Height = height,
			Background = background,
			Foreground = foreground,
			BorderBrush = UiBorderBrush,
			BorderThickness = new Thickness(1),
			FontSize = 14,
			Cursor = Cursors.Hand,
			Padding = new Thickness(10, 4, 10, 4),
			Template = template
		};
	}

	private static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color));

	private void StepValue(float amount)
	{
		float value = TryGetInputValue(out float parsed) ? parsed : _currentValue;
		SetInputValue(Math.Clamp(value + amount, MinValue, MaxValue));
	}

	private void SetInputValue(float value)
	{
		ValueInput.Text = value.ToString("0.##", CultureInfo.InvariantCulture);
		ValueInput.CaretIndex = ValueInput.Text.Length;
	}

	private bool TryGetInputValue(out float value)
	{
		string normalized = ValueInput.Text.Trim().Replace(',', '.');
		return float.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && !float.IsNaN(value) && !float.IsInfinity(value) && value >= MinValue && value <= MaxValue;
	}

	private void ValidateInput()
	{
		bool valid = TryGetInputValue(out _);
		ApplyBtn.IsEnabled = valid && (MemoryHook.FindJuvio() != null || _applied);
		ValueInput.BorderBrush = valid ? AccentBrush : ErrorBrush;
		ValidationText.Foreground = valid ? MutedBrush : ErrorBrush;
		ValidationText.Text = valid ? "Allowed range: 20–80 · decimals accepted" : "Enter a number from 20 to 80";
	}

	private void ApplyCurrentValue()
	{
		if (!TryGetInputValue(out float value))
		{
			ValidateInput();
			ValueInput.Focus();
			ValueInput.SelectAll();
			return;
		}
		_currentValue = value;
		string? error = _applied && _hook.IsActive ? _hook.SetHeight(value) : _hook.Enable(value);
		if (error != null)
		{
			StatusText.Text = error;
			MessageBox.Show(error, "Apply failed", MessageBoxButton.OK, MessageBoxImage.Hand);
			return;
		}
		_applied = true;
		_freezeTimer.Start();
		DisableBtn.IsEnabled = true;
		ApplyBtn.Content = "เปลี่ยนค่า";
		RefreshStatus();
	}

	private void DisableBtn_Click(object sender, RoutedEventArgs e)
	{
		_hook.Disable();
		_applied = false;
		_reapplyBusy = false;
		_reapplyCooldown = 0;
		_mapStableCount = 0;
		_freezeTimer.Stop();
		ApplyBtn.Content = "ใช้งาน";
		DisableBtn.IsEnabled = false;
		RefreshStatus();
	}

	private static void SafeRun(Action action) { try { action(); } catch { } }

	private static bool IsRunAsAdmin()
	{
		using WindowsIdentity identity = WindowsIdentity.GetCurrent();
		return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
	}

	private void OnMaintainTick() { if (_applied) _hook.TickMaintain(); }

	private void TryAutoReapply()
	{
		if (!_applied || _reapplyBusy || _reapplyCooldown > 0) return;
		_reapplyBusy = true;
		try
		{
			string? error = _hook.TryReapply(_currentValue);
			if (error != null)
			{
				_reapplyCooldown = 3;
				StatusText.Text = "Waiting for map... (" + error + ")";
				return;
			}
			StatusText.Text = $"ACTIVE  ·  VALUE {_currentValue:0.##}  ·  AUTO CONNECTED";
		}
		finally { _reapplyBusy = false; }
	}

	private void RefreshStatus()
	{
		if (_reapplyCooldown > 0) _reapplyCooldown--;
		if (_applied)
		{
			switch (_hook.TickMaintain())
			{
				case MaintainStatus.Ok:
					_mapStableCount++;
					float? live = _hook.ReadLiveHeight();
					StatusText.Text = live.HasValue ? $"ACTIVE  ·  VALUE {_currentValue:0.##}  ·  LIVE {live:0.##}" : $"ACTIVE  ·  VALUE {_currentValue:0.##}  ·  CONNECTED";
					break;
				case MaintainStatus.MapLoading:
					_mapStableCount = 0;
					StatusText.Text = "MAP CHANGING  ·  WAITING FOR LOAD";
					break;
				default:
					_mapStableCount++;
					StatusText.Text = "RECONNECTING...";
					if (_mapStableCount >= 2) TryAutoReapply();
					break;
			}
			return;
		}

		Process? process = MemoryHook.FindJuvio();
		if (process != null)
		{
			string? mismatch = MemoryHook.GetBitnessMismatchMessage(process);
			if (mismatch != null) { StatusText.Text = mismatch; ApplyBtn.IsEnabled = false; return; }
			StatusText.Text = $"พร้อมใช้งาน  · ACD";
		}
		else StatusText.Text = "ไม่พร้อมใช้งาน  · เปิดเกม Hon ก่อน";
		ApplyBtn.IsEnabled = process != null && TryGetInputValue(out _);
	}

	protected override void OnClosed(EventArgs e)
	{
		_statusTimer.Stop();
		_freezeTimer.Stop();
		_hook.Dispose();
		base.OnClosed(e);
	}
}
