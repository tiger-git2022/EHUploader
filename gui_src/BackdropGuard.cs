using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace EHUploader;

/// <summary>
/// 解决 Windows 11 下切换屏幕缩放、分辨率，或解锁 / 远程桌面重连后，
/// WPF-UI 的 Acrylic / Mica 窗口背景失效并变成纯黑的问题。
/// 显示设置变化时 DWM 会重置合成表面，或 WindowChrome 重新写入非 -1 的玻璃边距，
/// 而 FluentWindow 不会自动重建系统背景；这里在变更稳定后强制移除并重新应用一次背景。
/// </summary>
internal sealed class BackdropGuard
{
	private const int WmDisplayChange = 0x007E;
	private const int WmDpiChanged = 0x02E0;
	private const int WmDwmCompositionChanged = 0x031E;
	private const int WmThemeChanged = 0x031A;

	private const uint SwpNoSize = 0x0001;
	private const uint SwpNoMove = 0x0002;
	private const uint SwpNoZOrder = 0x0004;
	private const uint SwpNoActivate = 0x0010;
	private const uint SwpFrameChanged = 0x0020;

	[StructLayout(LayoutKind.Sequential)]
	private struct Margins
	{
		public int Left;
		public int Right;
		public int Top;
		public int Bottom;
	}

	[DllImport("dwmapi.dll")]
	private static extern int DwmExtendFrameIntoClientArea(IntPtr hWnd, ref Margins margins);

	[DllImport("dwmapi.dll")]
	private static extern int DwmFlush();

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

	private readonly FluentWindow _window;
	private readonly Action _afterRefresh;
	private readonly DispatcherTimer _debounce;
	private HwndSource _source;
	private bool _pending;
	private bool _closed;

	private BackdropGuard(FluentWindow window, Action afterRefresh)
	{
		_window = window;
		_afterRefresh = afterRefresh;
		_debounce = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher)
		{
			Interval = TimeSpan.FromMilliseconds(350),
		};
		_debounce.Tick += OnDebounceTick;

		_window.SourceInitialized += OnSourceInitialized;
		_window.DpiChanged += OnDpiChanged;
		_window.IsVisibleChanged += OnVisibleChanged;
		_window.StateChanged += OnStateChanged;
		_window.Closed += OnClosed;

		SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
		SystemEvents.SessionSwitch += OnSessionSwitch;

		if (PresentationSource.FromVisual(_window) is HwndSource existing)
		{
			Hook(existing);
		}
	}

	public static WindowBackdropType CurrentBackdrop { get; set; } = WindowBackdropType.Mica;
	public static int CurrentTintPercent { get; set; }

	public static void Attach(FluentWindow window, Action afterRefresh = null)
	{
		_ = new BackdropGuard(window, afterRefresh);
	}

	/// <summary>让弹出子窗口沿用主窗口当前的背景材质（亚克力 / 云母 / 无）和亚克力底色深浅。</summary>
	public static void AttachDialog(FluentWindow window)
	{
		WindowBackdropType backdrop = CurrentBackdrop;
		window.WindowBackdropType = backdrop;

		Rectangle tint = null;
		if (window.Content is Grid root)
		{
			tint = new Rectangle { IsHitTestVisible = false, Opacity = 0 };
			if (root.RowDefinitions.Count > 1)
			{
				Grid.SetRowSpan(tint, root.RowDefinitions.Count);
			}
			if (root.ColumnDefinitions.Count > 1)
			{
				Grid.SetColumnSpan(tint, root.ColumnDefinitions.Count);
			}
			Panel.SetZIndex(tint, -100);
			root.Children.Insert(0, tint);
		}

		void UpdateTint()
		{
			if (tint == null)
			{
				return;
			}
			bool acrylic = window.WindowBackdropType == WindowBackdropType.Acrylic;
			bool dark = ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark;
			tint.Fill = new SolidColorBrush(dark ? Color.FromRgb(0x20, 0x20, 0x20) : Color.FromRgb(0xF3, 0xF3, 0xF3));
			tint.Opacity = acrylic ? Math.Max(0, Math.Min(100, CurrentTintPercent)) / 100.0 : 0.0;
		}

		void OnSourceInitialized(object sender, EventArgs e)
		{
			if (backdrop != WindowBackdropType.None && WindowBackdrop.IsSupported(backdrop))
			{
				WindowBackdrop.ApplyBackdrop(window, backdrop);
				if (ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark)
				{
					WindowBackgroundManager.ApplyDarkThemeToWindow(window);
				}
				else
				{
					WindowBackgroundManager.RemoveDarkThemeFromWindow(window);
				}
				window.Background = Brushes.Transparent;
			}
			UpdateTint();
		}

		void OnThemeChanged(ApplicationTheme theme, Color accent)
		{
			try
			{
				window.Dispatcher.BeginInvoke((Action)UpdateTint);
			}
			catch
			{
			}
		}

		window.SourceInitialized += OnSourceInitialized;
		ApplicationThemeManager.Changed += OnThemeChanged;
		window.Closed += delegate
		{
			window.SourceInitialized -= OnSourceInitialized;
			ApplicationThemeManager.Changed -= OnThemeChanged;
		};

		UpdateTint();
		Attach(window, UpdateTint);
	}

	private void OnSourceInitialized(object sender, EventArgs e)
	{
		if (PresentationSource.FromVisual(_window) is HwndSource src)
		{
			Hook(src);
		}
	}

	private void Hook(HwndSource src)
	{
		if (_source != null)
		{
			return;
		}
		_source = src;
		_source.AddHook(WndProc);
	}

	private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
	{
		if (msg == WmDpiChanged || msg == WmDisplayChange || msg == WmDwmCompositionChanged || msg == WmThemeChanged)
		{
			ScheduleRefresh();
		}
		return IntPtr.Zero;
	}

	private void OnDpiChanged(object sender, DpiChangedEventArgs e)
	{
		ScheduleRefresh();
	}

	private void OnDisplaySettingsChanged(object sender, EventArgs e)
	{
		ScheduleRefreshFromAnyThread();
	}

	private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
	{
		if (e.Reason == SessionSwitchReason.SessionUnlock
			|| e.Reason == SessionSwitchReason.ConsoleConnect
			|| e.Reason == SessionSwitchReason.RemoteConnect)
		{
			ScheduleRefreshFromAnyThread();
		}
	}

	private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
	{
		if (_pending && _window.IsVisible && _window.WindowState != WindowState.Minimized)
		{
			ScheduleRefresh();
		}
	}

	private void OnStateChanged(object sender, EventArgs e)
	{
		if (_pending && _window.IsVisible && _window.WindowState != WindowState.Minimized)
		{
			ScheduleRefresh();
		}
	}

	private void ScheduleRefreshFromAnyThread()
	{
		if (_closed)
		{
			return;
		}
		try
		{
			_window.Dispatcher.BeginInvoke((Action)ScheduleRefresh);
		}
		catch
		{
		}
	}

	private void ScheduleRefresh()
	{
		if (_closed)
		{
			return;
		}
		// 窗口在托盘隐藏或最小化时先记下标记，等恢复显示时再刷新背景
		if (!_window.IsVisible || _window.WindowState == WindowState.Minimized)
		{
			_pending = true;
			return;
		}
		_pending = false;
		_debounce.Stop();
		_debounce.Start();
	}

	private void OnDebounceTick(object sender, EventArgs e)
	{
		_debounce.Stop();
		if (_closed)
		{
			return;
		}
		if (!_window.IsVisible || _window.WindowState == WindowState.Minimized)
		{
			_pending = true;
			return;
		}
		RefreshBackdrop();
	}

	private void RefreshBackdrop()
	{
		WindowBackdropType backdrop = _window.WindowBackdropType;
		if (backdrop == WindowBackdropType.None || !WindowBackdrop.IsSupported(backdrop))
		{
			return;
		}
		IntPtr hwnd = new WindowInteropHelper(_window).Handle;
		if (hwnd == IntPtr.Zero)
		{
			return;
		}
		try
		{
			// 先移除再等 DWM 提交一次，再重新应用：避免 DWM 缓存同一个属性导致不重建亚克力合成层
			WindowBackdrop.RemoveBackdrop(_window);
			try
			{
				DwmFlush();
			}
			catch
			{
			}
			if (!WindowBackdrop.ApplyBackdrop(_window, backdrop))
			{
				return;
			}
			if (ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark)
			{
				WindowBackgroundManager.ApplyDarkThemeToWindow(_window);
			}
			else
			{
				WindowBackgroundManager.RemoveDarkThemeFromWindow(_window);
			}
			_window.Background = Brushes.Transparent;
			if (PresentationSource.FromVisual(_window) is HwndSource src && src.CompositionTarget != null)
			{
				src.CompositionTarget.BackgroundColor = Colors.Transparent;
			}
			var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
			DwmExtendFrameIntoClientArea(hwnd, ref margins);
			SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
			_window.InvalidateVisual();
			_afterRefresh?.Invoke();
		}
		catch
		{
		}
	}

	private void OnClosed(object sender, EventArgs e)
	{
		_closed = true;
		_debounce.Stop();
		_debounce.Tick -= OnDebounceTick;
		_window.SourceInitialized -= OnSourceInitialized;
		_window.DpiChanged -= OnDpiChanged;
		_window.IsVisibleChanged -= OnVisibleChanged;
		_window.StateChanged -= OnStateChanged;
		_window.Closed -= OnClosed;
		SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
		SystemEvents.SessionSwitch -= OnSessionSwitch;
		if (_source != null)
		{
			_source.RemoveHook(WndProc);
			_source = null;
		}
	}
}
