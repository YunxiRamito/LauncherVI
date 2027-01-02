using System.IO.Compression;
using LauncherVI.Updates;

switch (args)
{
    case ["canonicalize", var input, var output]:
        DeltaBuilder.Canonicalize(input, output);
        break;
    case ["verify", var baseline, var target, var patch]:
        DeltaBuilder.Verify(baseline, target, patch);
        break;
    case [_, _, _] or [_, _, _, "--files-only"]:
        // Spend the extra CPU once on the release machine, not on each client.
        DeltaBuilder.Build(args[0], args[1], args[2], filesOnly: args.Length == 4, level: CompressionLevel.SmallestSize);
        break;
    default:
        Console.Error.WriteLine("Usage: DeltaBuilder canonicalize input.zip output.zip | old.zip target.zip out.delta [--files-only] | verify old.zip target.zip patch.delta");
        return 2;
}
return 0;
