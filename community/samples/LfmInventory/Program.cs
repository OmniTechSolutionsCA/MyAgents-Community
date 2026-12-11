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
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));

Console.Error.WriteLine("Warming up the model and checking the tool round trip.");
var warmup = await InventorySmoke.RunAsync(client, deadline.Token, warehouse: "south");
if (!warmup.Passed)
{
    Console.Error.WriteLine($"Warm-up failed after {warmup.ModelRequests} model requests and {warmup.ToolCalls} tool calls.");
    return 1;
}

Console.Error.WriteLine("Running the measured lookup.");
var result = await InventorySmoke.RunAsync(client, deadline.Token);
Console.WriteLine(JsonSerializer.Serialize(result));
return result.Passed ? 0 : 1;
