// A server as a debug target (ADR-016, the scenario "A server or a service"): a Generic Host whose one service does a
// small piece of work at a steady beat, as a server answers its requests, until the host stops it.
//
// Argument: <marker file>. The program appends one word per line to it, so a test can tell what ran:
//   beat             one piece of work was done
//   stopping         the host was asked to stop
//   service-stopped  the service had finished its work
//   host-stopped     the host's run had returned; the program then returns 0
//   cap              nobody asked within 120 s, and the program asked itself
//
// Who can ask it to stop: the host's console lifetime listens to SIGINT and SIGTERM, and on Windows to CTRL+C and
// CTRL+BREAK, which is what drhook_stop sends (ADR-016 6.4). Its owner can also write the line "stop" to its standard
// input. A program DrHook launched has an empty standard input, and reads nothing from it.
//
// The tests' breakpoint is the line of Served.One that carries a marker in its comment. It is a plain method, called by
// the service, so the breakpoint does not depend on how an async method is compiled.

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

string marker = args[0];

HostApplicationBuilder builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    // This program's own directory, not the working directory: the host watches its content root for configuration.
    ContentRootPath = AppContext.BaseDirectory,
});
builder.Logging.ClearProviders();
builder.Services.AddSingleton(new Served(marker));
builder.Services.AddHostedService<BeatService>();
using IHost host = builder.Build();

Served served = host.Services.GetRequiredService<Served>();
IHostApplicationLifetime lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
lifetime.ApplicationStopping.Register(() => served.Mark("stopping"));

new Thread(() =>
{
    while (Console.In.ReadLine() is { } line)
        if (line == "stop") lifetime.StopApplication();
}) { IsBackground = true, Name = "owner" }.Start();

using var cap = new Timer(_ =>
{
    served.Mark("cap");
    lifetime.StopApplication();
}, null, TimeSpan.FromSeconds(120), Timeout.InfiniteTimeSpan);

host.Run();
served.Mark("host-stopped");
return 0;

/// <summary>What the server does, and its record of it in the marker file.</summary>
sealed class Served(string marker)
{
    private readonly object _one = new();

    public void Mark(string word)
    {
        lock (_one) File.AppendAllText(marker, word + "\n");
    }

    public int One(int done)
    {
        int now = done + 1;
        Mark("beat"); // BEAT_HERE
        return now;
    }
}

/// <summary>Does one piece of work every 100 ms until the host stops it.</summary>
sealed class BeatService(Served served) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int done = 0;
        try
        {
            while (true)
            {
                await Task.Delay(100, stoppingToken); // time: the program's own, the beat of its work
                done = served.One(done);
            }
        }
        catch (OperationCanceledException)
        {
            // the host asked the service to stop
        }
        served.Mark("service-stopped");
    }
}
