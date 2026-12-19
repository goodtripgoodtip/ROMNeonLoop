using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class PrivateGameServices
{
    private const string Settings = "globalgamemanagers";
    private const string Callbacks = "RuntimeInitializeOnLoads.json";
    private const string StockSettings = "1BD088CD430C183045120B7F17DC89DCDA2A7E80ECC2BC11AE1DF03BF99A1A28";
    private const string StockCallbacks = "A7CB8772019FE57F6BFEBCEC516932FD51DD9AB827DDC78A322D9C06ED21CE7A";
    private const string LocalSettings = "8179EBC132348D5C213456E37B521ABA0B909DBCF69808AA31B5895D0486C79C";
    private const string LocalCallbacks = "8FCFF3627B88440EFB3269F38C3283F5C7ECDC185200AD91270D8BC6D382CAEC";

    internal static void Stage(string steam, string staging)
    {
        GameInstaller.InstallFiles.RequireSeparate(steam, staging);
        byte[] settings = ReadStock(steam, Settings, StockSettings);
        byte[] callbacks = ReadStock(steam, Callbacks, StockCallbacks);
        byte[] wrapper = SteamNetworkingStartup.Prepare(
            ReadStock(steam, SteamNetworkingStartup.FileName, SteamNetworkingStartup.StockHash),
            Path.Combine(steam, "ROM_Data", "Managed"));
        if (Digest(wrapper) != SteamNetworkingStartup.PrivateHash)
            throw new InvalidDataException("The private Steamworks startup patch could not be verified.");
        const int unityConnect = 2568016;
        const int analyticsStartup = 2568354;
        const int coreStats = 2568355;
        const int adsStartup = 2568357;
        settings[unityConnect] = settings[analyticsStartup] = settings[coreStats] = settings[adsStartup] = 0;
        var manifest = JsonNode.Parse(callbacks)!;
        var entries = manifest["root"]!.AsArray();
        entries.Remove(entries.Single(entry => (string)entry!["assemblyName"] == "Unity.Services.Analytics" &&
            (string)entry["className"] == "Ua2CoreInitializeCallback" && (string)entry["methodName"] == "Register"));
        byte[] local = JsonSerializer.SerializeToUtf8Bytes(manifest);
        if (Digest(settings) != LocalSettings || Digest(local) != LocalCallbacks)
            throw new InvalidDataException("The private Unity settings could not be verified.");
        File.WriteAllBytes(Path.Combine(staging, "ROM_Data", Settings), settings);
        File.WriteAllBytes(Path.Combine(staging, "ROM_Data", Callbacks), local);
        File.WriteAllBytes(Path.Combine(staging, "ROM_Data", SteamNetworkingStartup.FileName), wrapper);
    }

    internal static bool IsStaged(string folder) =>
        Matches(folder, Settings, LocalSettings) && Matches(folder, Callbacks, LocalCallbacks) &&
        Matches(folder, SteamNetworkingStartup.FileName, SteamNetworkingStartup.PrivateHash);

    private static bool Matches(string folder, string file, string hash)
    {
        string path = Path.Combine(folder, "ROM_Data", file);
        return File.Exists(path) && Digest(File.ReadAllBytes(path)) == hash;
    }

    private static byte[] ReadStock(string steam, string name, string expected)
    {
        byte[] bytes = File.ReadAllBytes(Path.Combine(steam, "ROM_Data", name));
        if (Digest(bytes) != expected)
            throw new InvalidDataException($"Unsupported Steam file {name}. Verify 2064 in Steam and try again.");
        return bytes;
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
