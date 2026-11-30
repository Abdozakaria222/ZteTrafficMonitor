using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Service;

// ZTE Traffic Monitor - background monitoring server.
// Runs as a Windows service (installed by Install.bat) and keeps collecting while no window is open.
// Can also be started from a console for troubleshooting: ZteTrafficMonitor.Service.exe

AppPaths.EnsureDataFolders();

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options => options.ServiceName = AppInfo.ServiceName);
builder.Logging.ClearProviders();
builder.Logging.AddProvider(new FileLoggerProvider(AppPaths.LogDir, "service"));
if (!WindowsServiceHelpers.IsWindowsService())
{
    builder.Logging.AddConsole();
}

builder.Services.AddSingleton<ServiceRuntime>();
builder.Services.AddHostedService<CollectorWorker>();
builder.Services.AddHostedService<IpcServerWorker>();
builder.Services.AddHostedService<MaintenanceWorker>();
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(20));

var host = builder.Build();
host.Run();
