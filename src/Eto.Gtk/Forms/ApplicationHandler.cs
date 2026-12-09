using Eto.GtkSharp.Drawing;
using Eto.GtkSharp.Forms;
namespace Eto.GtkSharp.Forms
{
#if GTK3
	public class ApplicationHandler : WidgetHandler<Gtk.Application, Eto.Forms.Application, Eto.Forms.Application.ICallback>, Eto.Forms.Application.IHandler
#else
	public class ApplicationHandler : WidgetHandler<object, Application, Application.ICallback>, Application.IHandler
#endif
	{
		internal static List<string> TempFiles = new List<string>();

		bool attached;
		bool _stopRequested;
		Gtk.StatusIcon statusIcon;
		readonly List<ManualResetEvent> invokeResetEvents = new List<ManualResetEvent>();
		LinuxSystemTheme _systemTheme;
		ThemeStyle? _lastDetectedTheme;
		uint? _portalColorScheme;
		bool _themeNotificationsAttached;
		static readonly NativeMethods.GSourceFunc waitTimeoutElapsed = data =>
		{
			Marshal.WriteInt32(data, 1);
			return false;
		};

		public static ApplicationHandler Instance => Eto.Forms.Application.Instance?.Handler as ApplicationHandler;
		internal uint? PortalColorScheme => _portalColorScheme;

		protected override void Initialize()
		{
			base.Initialize();
			Helper.Init();

			if (SynchronizationContext.Current == null)
				SynchronizationContext.SetSynchronizationContext(new GtkSynchronizationContext());

#if GTK3
			Control = new Gtk.Application(null, GLib.ApplicationFlags.None);
			Control.Register(GLib.Cancellable.Current);
			Helper.UseHeaderBar = true;
#else
			Helper.UseHeaderBar = false;
#endif
			ThemeHandler.EnsureSystemDefaults();
			if (EtoEnvironment.Platform.IsLinux)
			{
				_systemTheme = new LinuxSystemTheme(OnPortalColorSchemeChanged, AsyncInvoke);
				_systemTheme.Start();
				_portalColorScheme = ThemeHandler.NormalizePortalColorScheme(LinuxSystemTheme.ReadColorScheme());
				if (_portalColorScheme != null)
					Gtk.Settings.Default.ApplicationPreferDarkTheme = _portalColorScheme == 1;
			}
			_lastDetectedTheme = ThemeHandler.GetSystemThemeStyle(_portalColorScheme);
		}

		void OnUnhandledException(GLib.UnhandledExceptionArgs e)
		{
			var unhandledExceptionArgs = new UnhandledExceptionEventArgs(e.ExceptionObject, e.IsTerminating);
			Callback.OnUnhandledException(Widget, unhandledExceptionArgs);
		}

		public static int MainThreadID { get; set; }

		public void RunIteration()
		{
			var timeoutTicks = Stopwatch.Frequency / 10; // 100 ms
			var start = Stopwatch.GetTimestamp();
			while (Gtk.Application.EventsPending() && Stopwatch.GetTimestamp() - start < timeoutTicks)
				Gtk.Application.RunIteration(false);
		}

		public unsafe void RunIteration(int millisecondsTimeout)
		{
			if (millisecondsTimeout != 0 && !Gtk.Application.EventsPending())
			{
				// One static callback avoids a managed proxy and native thunk per wait. It returns false because a repeating
				// source would keep waking any iteration nested inside this one at this cadence. The flag can live on the
				// stack: the callback runs only on this thread, and the finally removes an unfired source before the frame returns.
				var fired = 0;
				var timeout = millisecondsTimeout > 0 ? NativeMethods.g_timeout_add((uint)millisecondsTimeout, waitTimeoutElapsed, (IntPtr)(&fired)) : 0;

				try
				{
					Gtk.Application.RunIteration(true);
				}
				finally
				{
					if (timeout != 0 && fired == 0)
						GLib.Source.Remove(timeout);
				}
			}

			RunIteration();
		}

		public void Restart()
		{
			GLib.ExceptionManager.UnhandledException -= OnUnhandledException;
			Gtk.Application.Quit();

			RestartInternal();
		}

		string badgeLabel;

		public string BadgeLabel
		{
			get { return badgeLabel; }
			set
			{
				badgeLabel = value;
				// GtkStatusIcon is deprecated without a replacement in GTK 3, and is the only way to show the badge.
#pragma warning disable 612
				if (!string.IsNullOrEmpty(badgeLabel))
				{
					if (statusIcon == null)
					{
						statusIcon = new Gtk.StatusIcon();
						statusIcon.Activate += delegate
						{
							var form = Eto.Forms.Application.Instance.MainForm;
							if (form != null)
								form.BringToFront();
						};
					}

					var pixbuf = new Gdk.Pixbuf(Gdk.Colorspace.Rgb, true, 8, 32, 32);
					using(var bmpHandler = new BitmapHandler(pixbuf))
					{
						using(var bitmap     = new Bitmap(bmpHandler))
						{
							using (var graphics = new Graphics(bitmap))
							{
								graphics.Clear();
								DrawBadgeLabel(graphics, new Size(pixbuf.Width, pixbuf.Height), badgeLabel);
							}
						}
					}

					statusIcon.Pixbuf = pixbuf;
					statusIcon.Visible = true;
				}
				else if (statusIcon != null)
					statusIcon.Visible = false;
#pragma warning restore 612
			}
		}

		protected virtual void DrawBadgeLabel(Graphics graphics, Size size, string badgeLabel)
		{
			var rect = new Rectangle(size);
			rect.Inflate(-2, -2);
			graphics.FillEllipse(Brushes.Red, rect);
			using (var pen = new Pen(Colors.White, 2))
			{
				graphics.DrawEllipse(pen, rect);
			}
			using (var font = new Font(SystemFont.Bold, 10))
			{
				var labelSize     = graphics.MeasureString(font, badgeLabel);
				var labelPosition = ((PointF)(rect.Size - labelSize) / 2) + rect.Location;
				graphics.DrawText(font, Colors.White, labelPosition, badgeLabel);
			}

			graphics.Flush();
		}

		public void Invoke(System.Action action)
		{
			if (Thread.CurrentThread.ManagedThreadId == ApplicationHandler.MainThreadID)
				action();
			else
			{
				var resetEvent = new ManualResetEvent(false);
				lock (invokeResetEvents)
					invokeResetEvents.Add(resetEvent);

				Gtk.Application.Invoke(delegate
				{
					try
					{
						action();
					}
					finally
					{
						resetEvent.Set();
					}
				});
				resetEvent.WaitOne();
				lock (invokeResetEvents)
					invokeResetEvents.Remove(resetEvent);
			}
		}

		public void AsyncInvoke(System.Action action)
		{
			Gtk.Application.Invoke(delegate
			{
				action();
			});
		}

		public void Attach(object context)
		{
			attached = true;
			Control = context as Gtk.Application;
		}

		public void OnMainFormChanged()
		{
		}

		static readonly int[] s_iconSizes = { 16, 24, 32, 48, 64, 128, 256 };

		public Icon Icon
		{
			get
			{
				// icons the app gave all its windows, otherwise the one installed for its .desktop file
				var pixbufs = Gtk.Window.DefaultIconList;
				if (pixbufs != null && pixbufs.Length > 0)
					return new Icon(pixbufs.Select(r => IconFrame.FromControlObject(1, new Bitmap(new BitmapHandler(r.Copy())))));

				var name = Helper.AppId;
				var theme = Gtk.IconTheme.Default;
				if (string.IsNullOrEmpty(name) || theme == null || !theme.HasIcon(name))
					return null;
				var frames = new List<IconFrame>();
				foreach (var size in s_iconSizes)
				{
					try
					{
						var pixbuf = theme.LoadIcon(name, size, Gtk.IconLookupFlags.ForceSize);
						if (pixbuf != null)
							frames.Add(IconFrame.FromControlObject(1, new Bitmap(new BitmapHandler(pixbuf))));
					}
					catch (GLib.GException)
					{
						// the theme may not be able to render every size
					}
				}
				return frames.Count > 0 ? new Icon(frames) : null;
			}
		}

		public bool IsActive
		{
			get
			{
				if (_isActive != null)
					return _isActive.Value;

				var windows = Gtk.Window.ListToplevels();
				return windows.Any(r => r.HasFocus | r.HasToplevelFocus) | AnyIsActiveWindow(windows);
			}
		}


		UITimer _timer;
		bool? _isActive;
		bool _didGetFocus;
		internal void TriggerIsActiveChanged(bool gotFocus)
		{
			// don't do anything until we really need to know.
			if (!IsEventHandled(Application.IsActiveChangedEvent))
				return;

			_didGetFocus |= gotFocus;

			if (_timer == null)
			{
				// use a timer as the active window does not get updated immediately or when showing the task switcher
				// not sure if there's a platform-specific way to do this that would work better...
				_timer = new UITimer();
				_timer.Elapsed += (sender, e) =>
				{
					var windows = Gtk.Window.ListToplevels();
					// first, check if any window has focus.. then yes, we are the active application.
					bool isActive = _didGetFocus | windows.Any(r => r.HasFocus | r.HasToplevelFocus);
					if (!isActive)
					{
						// no windows have focus, so check the active window
						isActive = AnyIsActiveWindow(windows);

						// we are "active" but not really as there's no top level window with focus.
						// so keep checking until one of the top levels actually has focus or the active window changes.
						if (isActive || _didGetFocus)
							_timer.Interval = 0.5;
						else
							_timer.Stop();

					}
					else
						_timer.Stop();

					_didGetFocus = false;

					if (_isActive != isActive)
					{
						_isActive = isActive;
						Callback.OnIsActiveChanged(Widget, EventArgs.Empty);
					}
				};
			}
			_timer.Interval = 0.2;
			_timer.Start();
		}

		private static bool AnyIsActiveWindow(Gtk.Window[] windows)
		{
			// the window manager reports which toplevel is active through its focused state
			for (int i = 0; i < windows.Length; i++)
			{
				var gdkwindow = windows[i].GetWindow();
				if (gdkwindow != null && gdkwindow.State.HasFlag(Gdk.WindowState.Focused))
					return true;
			}

			return false;
		}

		public void RegisterIsActiveChanged(Gtk.Window window)
		{
			new WindowActiveHelper(window);
		}

		class WindowActiveHelper
		{
			Gtk.Window _window;

			public WindowActiveHelper(Gtk.Window window)
			{
				if (window == null)
					return;
				_window = window;
				_window.AddEvents((int)Gdk.EventMask.FocusChangeMask);
				_window.FocusInEvent += _window_FocusInEvent;
				_window.FocusOutEvent += _window_FocusOutEvent;
			}

			private void _window_FocusOutEvent(object o, Gtk.FocusOutEventArgs args)
			{
				Instance.TriggerIsActiveChanged(false);
			}

			private void _window_FocusInEvent(object o, Gtk.FocusInEventArgs args)
			{
				Instance.TriggerIsActiveChanged(true);
			}

		}

		public void Run()
		{
			MainThreadID = Thread.CurrentThread.ManagedThreadId;
			_stopRequested = false;

			// Notification init is deferred to the first Notification.Show (see LinuxNotificationHandler.Init):
			// it makes a synchronous D-Bus GetCapabilities call that can block for the full ~25s D-Bus timeout
			// when org.freedesktop.Notifications is unowned or served by a slow/broken activatable stub, which
			// otherwise froze every application launch here on the main thread.
			Callback.OnInitialized(Widget, EventArgs.Empty);
			if (!attached)
			{
				if (!_stopRequested)
					Gtk.Application.Run();
				lock (invokeResetEvents)
				{
					// set all invokes so threads will continue when run loop exits
					foreach (var reset in invokeResetEvents)
						reset.Set();
					invokeResetEvents.Clear();
				}
			}

			if (EtoEnvironment.Platform.IsLinux)
				LinuxNotificationHandler.DeInit();
			foreach (var file in TempFiles)
				File.Delete(file);
		}

		public override void AttachEvent(string id)
		{
			switch (id)
			{
				case Eto.Forms.Application.TerminatingEvent:
					// called automatically
					break;
				case Eto.Forms.Application.UnhandledExceptionEvent:
					GLib.ExceptionManager.UnhandledException += OnUnhandledException;
					break;
				case Eto.Forms.Application.NotificationActivatedEvent:
					// handled by NotificationHandler
					break;
				case Eto.Forms.Application.IsActiveChangedEvent:
					break;
				case Eto.Forms.Application.ThemeChangedEvent:
					if (!_themeNotificationsAttached)
					{
						// Listen for OS/system theme changes via GtkSettings property notifications
						var settings = Gtk.Settings.Default;
						settings.AddNotification("gtk-theme-name", OnSettingsThemeChanged);
						settings.AddNotification("gtk-application-prefer-dark-theme", OnSettingsThemeChanged);
						_themeNotificationsAttached = true;
					}
					break;
				default:
					base.AttachEvent(id);
					break;
			}
		}

		public void Quit()
		{
			var args = new CancelEventArgs();
			Callback.OnTerminating(Widget, args);
			if (args.Cancel)
				return;

			foreach (var window in Widget.Windows.ToList())
			{
				window.Close();
				if (window.Loaded)
					return;
			}

			Stop();
		}

		internal void Stop()
		{
			_stopRequested = true;
			// Initialized runs before the main loop, which gtk_main_quit requires.
			if (Gtk.Main.Level() > 0)
				Gtk.Application.Quit();
		}

		public bool QuitIsSupported { get { return true; } }

		public void Open(string url)
		{
			try
			{
				Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
			}
			catch
			{
				// Fall back to GIO's default handler when the runtime does not support UseShellExecute.
				// Uri escapes anything invalid, and turns an absolute path into a file:// uri.
				var uri = Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed.AbsoluteUri : url;
				Gtk.Global.ShowUriOnWindow(null, uri, Gtk.Global.CurrentEventTime);
			}
		}

		public Keys CommonModifier { get { return Keys.Control; } }

		public Keys AlternateModifier { get { return Keys.Alt; } }

		Theme _currentTheme;
		bool _settingTheme;

		bool IsSystemTheme => _currentTheme == null
			|| _currentTheme.Handler is ThemeHandler { Control: GtkThemeStyle.System };

		void OnSettingsThemeChanged(object o, GLib.NotifyArgs args)
		{
			if (_settingTheme || !IsSystemTheme)
				return;
			_lastDetectedTheme = ThemeHandler.GetSystemThemeStyle(_portalColorScheme);
			Callback.OnThemeChanged(Widget, EventArgs.Empty);
		}

		void OnPortalColorSchemeChanged(uint? colorScheme)
		{
			colorScheme = ThemeHandler.NormalizePortalColorScheme(colorScheme);
			if (_portalColorScheme == colorScheme)
				return;
			_portalColorScheme = colorScheme;
			if (!IsSystemTheme)
				return;

			ApplyTheme(Theme);
			CheckAndUpdateSystemTheme();
		}

		void CheckAndUpdateSystemTheme()
		{
			var detectedTheme = ThemeHandler.GetSystemThemeStyle(_portalColorScheme);
			if (_lastDetectedTheme == detectedTheme)
				return;

			_lastDetectedTheme = detectedTheme;
			Callback.OnThemeChanged(Widget, EventArgs.Empty);
		}

		public Theme Theme
		{
			get => _currentTheme ??= (Platform.Instance.CreateShared<Themes.IHandler>() as ThemesHandler)?.System;
			set
			{
				_currentTheme = value;
				ApplyTheme(value);
				_lastDetectedTheme = IsSystemTheme ? ThemeHandler.GetSystemThemeStyle(_portalColorScheme) : null;
				Callback.OnThemeChanged(Widget, EventArgs.Empty);
			}
		}

		void ApplyTheme(Theme theme)
		{
			if (theme?.Handler is not ThemeHandler handler)
				return;

			_settingTheme = true;
			try
			{
				handler.SetTheme(_portalColorScheme);
			}
			finally
			{
				_settingTheme = false;
			}
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing)
			{
				_systemTheme?.Dispose();
				_systemTheme = null;
				if (_themeNotificationsAttached)
				{
					var settings = Gtk.Settings.Default;
					settings.RemoveNotification("gtk-theme-name", OnSettingsThemeChanged);
					settings.RemoveNotification("gtk-application-prefer-dark-theme", OnSettingsThemeChanged);
					_themeNotificationsAttached = false;
				}
				if (_portalColorScheme != null && IsSystemTheme)
				{
					_portalColorScheme = null;
					ApplyTheme(_currentTheme);
				}
			}
			base.Dispose(disposing);
		}

		private void RestartInternal()
		{
			var cmdLine = GetCommandLineArgs();
			var entry = Assembly.GetEntryAssembly().Location;
			if (entry.EndsWith(".exe", StringComparison.InvariantCulture))
			{
				// mono or windows, use Process.Start()
				Process.Start(entry, cmdLine);
			}
			else if (entry.EndsWith(".dll", StringComparison.InvariantCulture))
			{
				// .net core, look for self-contained deployment
				var exeExtension = Environment.OSVersion.Platform == PlatformID.Win32NT ? ".exe" : null;
				var loader = Path.ChangeExtension(entry, exeExtension);

				if (File.Exists(loader))
				{
					// self contained deployment
					Process.Start(loader, cmdLine);
				}
				else
				{
					// use dotnet to run entry dll
					Process.Start("dotnet", $"{entry} {cmdLine}");
				}
			}
			else
			{
				// don't know how to handle this
				throw new NotImplementedException("Entry assembly has unknown extension " + entry);
			}
		}

		private string GetCommandLineArgs()
		{
			var cmdLine = string.Empty;
			var oldArgs = Environment.GetCommandLineArgs();
			if (oldArgs.Length > 1)
			{
				var args = new String[oldArgs.Length - 1];
				Array.Copy(oldArgs, 1, args, 0, args.Length);
				cmdLine = String.Join(" ", args);
			}

			return cmdLine;
		}
	}
}
