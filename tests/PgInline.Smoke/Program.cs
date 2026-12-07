using PgInline;

var version = PgInlineRuntime.AbiVersion;
if (version != 1)
    throw new InvalidOperationException($"Unexpected native ABI version: {version}");

Console.WriteLine($"PgInline native ABI {version} loaded successfully.");
