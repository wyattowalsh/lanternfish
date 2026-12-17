using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

// Read metadata only. Do not load the UWP app or attempt to run it on Linux.
if (args.Length != 1) throw new ArgumentException("Pass the managed-reference-check output directory.");
var operands = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
    .Select(f => (OpCode)f.GetValue(null)!).ToDictionary(code => code.Value, code => code.OperandType);
foreach (string config in new[] { "debug", "release" })
{
    var bytes = File.ReadAllBytes(Path.Combine(args[0], $"app-{config}.dll"));
    using var pe = new PEReader(new MemoryStream(bytes));
    var metadata = pe.GetMetadataReader();
    var target = metadata.MethodDefinitions.Single(h => metadata.GetString(metadata.GetMethodDefinition(h).Name) == "TraceUsage");
    int token = MetadataTokens.GetToken(target);
    var callers = new List<string>();
    foreach (var handle in metadata.MethodDefinitions)
    {
        var method = metadata.GetMethodDefinition(handle);
        if (method.RelativeVirtualAddress == 0) continue;
        var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes().AsSpan();
        while (!il.IsEmpty)
        {
            short op = il[0];
            il = il[1..];
            if (op == 0xfe)
            {
                op = unchecked((short)(0xfe00 | il[0]));
                il = il[1..];
            }
            var kind = operands[op];
            if (kind == OperandType.InlineMethod && BinaryPrimitives.ReadInt32LittleEndian(il) == token)
                callers.Add(metadata.GetString(method.Name));
            int length = kind switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BinaryPrimitives.ReadInt32LittleEndian(il),
                _ => 4
            };
            il = il[length..];
        }
    }
    string[] markers = { "[BackgroundMemory]", "launch previous=", "enter-before-trim",
        "enter-after-trim", "leave-before-restore", "limit-changing old=", "pressure" };
    int found = markers.Count(m => bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(m)) >= 0);
    Console.WriteLine($"{config} references={callers.Count} markers={found} methods=[{string.Join(", ", callers)}]");
    string[] expected = config == "debug"
        ? ["OnLaunchedCore", "App_EnteredBackground", "App_EnteredBackground", "App_LeavingBackground", "OnLimitChanging", "OnUsageIncreased"]
        : [];
    if (!callers.Order().SequenceEqual(expected.Order()) || found != (config == "debug" ? markers.Length : 0))
        throw new Exception("Unexpected diagnostic calls or markers");
}
