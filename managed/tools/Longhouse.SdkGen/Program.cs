using Longhouse.UE5;

if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine("Usage: Longhouse.SdkGen --input <umg_dump.txt> --output <dir> [--filter <substring>]");
    return 0;
}

string? input = null;
string? output = null;
string? filter = null;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--input" or "-i" when i + 1 < args.Length:
            input = args[++i];
            break;
        case "--output" or "-o" when i + 1 < args.Length:
            output = args[++i];
            break;
        case "--filter" or "-f" when i + 1 < args.Length:
            filter = args[++i];
            break;
    }
}

if (string.IsNullOrWhiteSpace(input) || string.IsNullOrWhiteSpace(output))
{
    Console.Error.WriteLine("Error: Both --input and --output are required.");
    return 1;
}

int count = SdkDumper.GenerateFromUmgDump(input, output, filter);
Console.WriteLine($"Generated {count} C# SDK wrapper file(s) in '{output}'.");
return 0;
