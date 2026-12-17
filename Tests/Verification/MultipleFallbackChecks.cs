using System.Reflection;
using ShiroBot.AiChatPlugin;
using ShiroBot.AiChatPlugin.Config;
using ShiroBot.AiChatPlugin.OpenAi;
using ShiroBot.AiChatPlugin.Tools;

internal static class MultipleFallbackChecks
{
    private static void Check(bool ok, string reason) { if (!ok) throw new Exception(reason); }
    private static (AiChatPlugin Plugin, ModelEntry Primary) Setup(string fallback)
    {
        var config = new PluginConfig { Models = [new() { Name = "primary", Provider = "p" },
            new() { Name = "first", Provider = "p" }, new() { Name = "last", Provider = "p" }] };
        config.Default.FallbackModel = fallback;
        config.Default.RetryOnTimeoutMaxAttempts = 2;
        config.Default.RetryOnTimeoutDelayMs = 100;
        var plugin = new AiChatPlugin();
        typeof(AiChatPlugin).GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(plugin, config);
        return (plugin, config.Models[0]);
    }

    private static Task<string> Execute(AiChatPlugin plugin, ModelEntry primary, Func<ModelEntry, Task<string>> operation, CancellationToken ct = default)
        => (Task<string>)typeof(AiChatPlugin).GetMethod("ExecuteTextWithFallbackAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(plugin, [primary, operation, ct, false])!;

    public static async Task RunAsync()
    {
        await OrderedRetriesAndGuardsAsync();
        await CancellationAndToolFailuresStopAsync();
        Console.WriteLine("PASS: multiple fallback models preserve retry order, skip missing/current/duplicate aliases and stop on cancellation or executed tools");
    }

    private static async Task OrderedRetriesAndGuardsAsync()
    {
        var (plugin, primary) = Setup(" missing, primary; p-primary\n p-first, FIRST，p-last, p-first ");
        var calls = new List<string>();
        var result = await Execute(plugin, primary, model =>
        {
            calls.Add(model.Name);
            return model.Name == "last" ? Task.FromResult("final answer") : Task.FromException<string>(new HttpRequestException("temporary"));
        });
        Check(result == "final answer" && calls.SequenceEqual(["primary", "primary", "first", "first", "last"]),
            "Each unique model must exhaust its own retries before the next configured fallback, with aliases and missing models skipped.");
        calls.Clear();
        var finalError = new InvalidOperationException("last model failed");
        try
        {
            await Execute(plugin, primary, model =>
            {
                calls.Add(model.Name);
                return Task.FromException<string>(model.Name == "last" ? finalError : new InvalidOperationException(model.Name));
            });
            throw new Exception("All models failing must throw.");
        }
        catch (InvalidOperationException ex)
        {
            Check(ReferenceEquals(ex, finalError) && calls.SequenceEqual(["primary", "first", "last"]),
                "Exhausting all fallbacks must return the failure without cycling models or wrapping it.");
        }
    }

    private static async Task CancellationAndToolFailuresStopAsync()
    {
        foreach (var cancel in new[] { true, false })
        {
            var (plugin, primary) = Setup("first,last");
            var calls = new List<string>();
            using var stop = new CancellationTokenSource();
            try
            {
                await Execute(plugin, primary, model =>
                {
                    calls.Add(model.Name);
                    if (model.Name == "primary") throw new InvalidOperationException("try fallback");
                    if (cancel) { stop.Cancel(); throw new OperationCanceledException(stop.Token); }
                    throw new ToolRoundResponseFailedException(new HttpRequestException("already executed tool"));
                }, stop.Token);
                throw new Exception("Terminal failure must propagate.");
            }
            catch (Exception ex) when (cancel ? ex is OperationCanceledException : ex is ToolRoundResponseFailedException)
            {
                Check(calls.SequenceEqual(["primary", "first"]), "Cancellation or executed tool failure on a fallback must stop before the next model.");
            }
        }
    }
}
