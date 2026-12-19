using SharedConfig;

// Test-only helper: launched as a REAL second process by CrossProcessConfigTests to
// prove that concurrent config patches from separate processes lose nothing.
// Usage: TelegramMusicStatus.Tests.Helper <configPath> <prefix> <count>
if (args.Length != 3)
{
    Console.Error.WriteLine("usage: helper <configPath> <prefix> <count>");
    return 2;
}

var store = new ConfigStore(args[0]);
var prefix = args[1];
var count = int.Parse(args[2]);

for (var i = 0; i < count; i++)
{
    var key = $"{prefix}{i}";
    var value = i;
    await store.PatchAsync(config => config[key] = value);
}

return 0;
