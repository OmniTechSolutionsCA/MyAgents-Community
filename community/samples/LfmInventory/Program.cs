using System.ClientModel;
using System.Text.Json;
using LfmInventory;
using Microsoft.Extensions.AI;
using OpenAI;

if (args.Length != 1 || !Uri.TryCreate(args[0], UriKind.Absolute, out var endpoint)
    || !endpoint.IsLoopback || endpoint.Scheme != Uri.UriSchemeHttp
    || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
{
    Console.Error.WriteLine("Usage: LfmInventory http://127.0.0.1:8080/v1");
    return 1;
}

using var client = new OpenAI.Chat.ChatClient("lfm3", new ApiKeyCredential("local"),
    new OpenAIClientOptions { Endpoint = endpoint }).AsIChatClient();
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(9));

Console.Error.WriteLine("Warming up the model and checking the tool round trip.");
var warmup = await InventorySmoke.RunAsync(client, InventoryCase.Warmup, deadline.Token);
if (!warmup.Passed)
{
    Console.Error.WriteLine($"Warm-up failed: {JsonSerializer.Serialize(warmup)}");
    return 1;
}

foreach (var scenario in InventoryCase.Measured)
{
    var result = await InventorySmoke.RunAsync(client, scenario, deadline.Token);
    Console.WriteLine(JsonSerializer.Serialize(result));
}

await foreach (var result in FeatureChecks.RunAsync(client, deadline.Token))
    Console.WriteLine(JsonSerializer.Serialize(result));

return 0;
