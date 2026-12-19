using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class SteamNetworkingStartup
{
    internal const string FileName = "Managed/com.rlabrecque.steamworks.net.dll";
    internal const string StockHash = "BDC9E487FDD729E114EBFA72870721ECCA16A1ACAAB23D7C21BD614691BDEE44";
    internal const string PrivateHash = "7E470E45A18F15EE2358CAAEFECACF81F8F25E3382B4DA8D1696E6CCD5787806";

    internal static byte[] Prepare(byte[] source, string managed)
    {
        using var resolver = new DefaultAssemblyResolver();
        resolver.RemoveSearchDirectory(".");
        resolver.RemoveSearchDirectory("bin");
        resolver.AddSearchDirectory(managed);
        using var input = new MemoryStream(source, writable: false);
        using var assembly = AssemblyDefinition.ReadAssembly(input, new ReaderParameters { AssemblyResolver = resolver });
        var context = assembly.MainModule.GetType("Steamworks.CSteamAPIContext");
        var body = context.Methods.Single(method => method.Name == "Init").Body;
        OmitUnusedInterfaces(body);
        using var output = new MemoryStream();
        assembly.Write(output);
        return output.ToArray();
    }

    private static void OmitUnusedInterfaces(MethodBody body)
    {
        var code = body.Instructions;
        Instruction Find(string name) => code.Single(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == name);
        var first = Find("SteamNetworkingSockets012");
        var messages = Find("SteamNetworkingMessages002");
        var next = Find("STEAMTIMELINE_INTERFACE_V004");
        var incoming = code.Single(i => i.Operand == first);
        var cleanup = body.ExceptionHandlers.Where(h => h.TryStart.Offset >= first.Offset &&
            h.HandlerEnd.Offset <= next.Offset).ToArray();
        if (first.Offset >= messages.Offset || messages.Offset >= next.Offset ||
            incoming.OpCode != OpCodes.Brfalse_S || cleanup.Length != 2 ||
            cleanup.Any(h => h.HandlerType != ExceptionHandlerType.Finally))
            throw new InvalidDataException("Unsupported Steamworks networking startup sequence.");

        incoming.Operand = next;
        foreach (var handler in cleanup)
            body.ExceptionHandlers.Remove(handler);
        int index = code.IndexOf(first);
        while (code[index] != next)
            code.RemoveAt(index);
    }
}
