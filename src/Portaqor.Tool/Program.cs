using Portaqor.Tool;

if (args is not ["dev", ..] || args.Contains("--help"))
{
    Console.WriteLine(DevOptions.Help);
    return args is [] or ["--help"] or ["-h"] or ["dev", ..] ? 0 : 2;
}

try
{
    return await DevRun.RunAsync(DevOptions.Parse(args[1..], Environment.GetEnvironmentVariable));
}
catch (DevException exception)
{
    await Console.Error.WriteLineAsync($"portaqor: {exception.Message}");
    return 2;
}
catch (InvalidOperationException exception)
{
    // From the temporary PostgreSQL, with everything that it has tried.
    await Console.Error.WriteLineAsync($"portaqor: {exception.Message}");
    return 1;
}
