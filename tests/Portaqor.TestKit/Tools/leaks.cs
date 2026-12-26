// Searches what a test run has written for tokens, invented secrets and names of invented people, also encoded. It is the last step of a
// complete run:
//   dotnet run tests/Portaqor.TestKit/Tools/leaks.cs -- <folder or file> [more]
// The names of tests in a result file are left out: the data of a theory is part of them, and tests give invented tokens to what they test.
// Ends with 1 when it finds something, and with 2 when there is nothing to search.
#:project ../Portaqor.TestKit.csproj
#:property PublishAot=false
using System.Text.RegularExpressions;
using Portaqor.TestKit;

var files = args.SelectMany(path => Directory.Exists(path) ? Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories) : [path]).Order().ToList();
if (files.Count == 0 || files.Exists(file => !File.Exists(file)))
{
    Console.Error.WriteLine("Usage: leaks.cs -- <folder or file> [more]. Each must exist and hold at least one file.");
    return 2;
}

var failed = 0;
foreach (var file in files)
{
    var text = File.ReadAllText(file);
    if (file.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) text = Regex.Replace(text, " name=\"[^\"]*\"", "");
    var found = Leaks.In(text, [.. Leaks.Secrets, .. Leaks.People]);
    if (found.Count == 0) continue;
    failed++;
    Console.WriteLine($"{file}: {string.Join(", ", found)}");
}

Console.WriteLine($"{files.Count} files searched, {failed} of them with a token, secret or name.");
return failed > 0 ? 1 : 0;
