using QuotaFloat.Startup;

var dataDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
var defaultDataDir = Path.Combine(dataDir, "QuotaFloat");

if (args.Length >= 2 && args[0] == AntigravityBridge.ArgumentFlag && !string.IsNullOrWhiteSpace(args[1]))
{
    defaultDataDir = args[1];
}
else if (args.Length >= 1 && args[0] != AntigravityBridge.ArgumentFlag && !string.IsNullOrWhiteSpace(args[0]))
{
    defaultDataDir = args[0];
}

var input = Console.In.ReadToEnd();
var forwarded = AntigravityBridge.ProcessStatusLineInput(input, defaultDataDir);
if (!string.IsNullOrEmpty(forwarded))
{
    Console.Out.Write(forwarded);
}
