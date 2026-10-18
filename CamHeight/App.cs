using System;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace CamHeight;

public sealed class App : Application
{
	protected override void OnStartup(StartupEventArgs e)
	{
		base.DispatcherUnhandledException += delegate(object _, DispatcherUnhandledExceptionEventArgs args)
		{
			WriteCrashLog(args.Exception);
			MessageBox.Show(
				"Cam Height encountered an error. Details were saved to CamHeight-error.log.\n\n" + args.Exception.Message,
				"Cam Height",
				MessageBoxButton.OK,
				MessageBoxImage.Error);
			args.Handled = true;
		};
		AppDomain.CurrentDomain.UnhandledException += delegate(object? _, UnhandledExceptionEventArgs args)
		{
			if (args.ExceptionObject is Exception exception)
			{
				WriteCrashLog(exception);
			}
		};
		base.OnStartup(e);
		MainWindow = new MainWindow();
		MainWindow.Show();
	}

	private static void WriteCrashLog(Exception exception)
	{
		try
		{
			string path = Path.Combine(AppContext.BaseDirectory, "CamHeight-error.log");
			File.AppendAllText(path, $"[{DateTime.Now:O}]\n{exception}\n\n");
		}
		catch
		{
		}
	}

	[STAThread]
	public static void Main()
	{
		new App().Run();
	}
}
