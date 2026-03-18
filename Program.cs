using RustCompiler.Codegen;

// ── Rust → TextIR Compiler CLI ──────────────────────────────────────────────
// Usage:
//   dotnet run -- <input.rs> [output.textir]          compile file
//   dotnet run -- --stdin [output.textir]             read from stdin
//   dotnet run -- --help
// ──────────────────────────────────────────────────────────────────────────────

if (args.Length == 0 || args[0] is "--help" or "-h")
{
    Console.WriteLine("rusty — Rust to Lattice TextIR compiler");
    Console.WriteLine();
    Console.WriteLine("Usage:");
    Console.WriteLine("  dotnet run -- <input.rs> [output.textir]  Compile a Rust source file");
    Console.WriteLine("  dotnet run -- --stdin [output.textir]     Read Rust source from stdin");
    Console.WriteLine("  dotnet run -- --help                      Show this help");
    Console.WriteLine();
    Console.WriteLine("If no output file is given the TextIR is written to stdout.");
    return 0;
}

string rustSource;
string moduleName;
string? outputPath = null;

if (args[0] == "--stdin")
{
    rustSource = Console.In.ReadToEnd();
    moduleName = "Main";
    outputPath = args.Length > 1 ? args[1] : null;
}
else
{
    var inputPath = args[0];
    if (!File.Exists(inputPath))
    {
        Console.Error.WriteLine($"Error: file not found: {inputPath}");
        return 1;
    }
    rustSource = File.ReadAllText(inputPath);
    moduleName = Path.GetFileNameWithoutExtension(inputPath);
    // capitalise first letter of module name
    moduleName = char.ToUpper(moduleName[0]) + moduleName[1..];
    outputPath = args.Length > 1 ? args[1] : null;
}

var emitter = new TextIrEmitter();

try
{
    var textIr = emitter.Compile(rustSource, moduleName);

    if (outputPath != null)
    {
        File.WriteAllText(outputPath, textIr);
        Console.WriteLine($"TextIR written to: {outputPath}");
    }
    else
    {
        Console.Write(textIr);
    }
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Compilation error: {ex.Message}");
    return 1;
}
