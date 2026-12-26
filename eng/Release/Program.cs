using Portaqor.Release;

// The release checks: dotnet run --project eng/Release -- <check> [options]. eng/check.sh runs all of them.
var check = args.FirstOrDefault();
// An option without a value, or with an empty one from an unset variable of a workflow, is not given.
string? Option(string name) => Array.IndexOf(args, name) is >= 0 and var at && at + 1 < args.Length && args[at + 1].Length > 0 ? args[at + 1] : null;
var strict = args.Contains("--strict");
var root = Repo.Root(Option("--root"));

// Not a check: the folder that a build in Docker restores from instead of nuget.org, see deploy/Dockerfile.
if (check == "locked-packages" && args.Length > 1)
{
    Image.CopyLockedPackages(root, Path.GetFullPath(args[1]));
    return 0;
}

Report report;
switch (check)
{
    case "licences":
        report = Licences.Check(root, LicenceRules.Read(root));
        break;
    case "vulnerabilities":
        report = Vulnerabilities.Check(root);
        break;
    case "private":
        report = PrivateCheck.Check(root);
        break;
    case "packages":
        report = Packages.Build(root, Option("--repository") ?? "https://github.com/example/portaqor.git");
        break;
    case "sign":
        var variable = Option("--password-variable");
        report = Signing.Run(root, Option("--certificate"), variable is null ? null : Environment.GetEnvironmentVariable(variable), Option("--timestamper"));
        break;
    case "bicep":
        report = Bicep.Check(root);
        break;
    case "image":
        report = Image.Check(root, Option("--image"));
        break;
    default:
        Console.Error.WriteLine("Usage: <licences|vulnerabilities|private|packages|sign|image|bicep|locked-packages folder> [--strict] [--root <folder>]");
        return 2;
}
return report.Print(check, strict);
