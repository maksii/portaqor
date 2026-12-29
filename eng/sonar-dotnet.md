# Check C# before a push

Run `node eng/sonar-dotnet.mjs origin/main` from the repository root.
A branch name or commit works as the comparison base. The check compares tracked files
in the current checkout with the merge base of that revision and `HEAD`.
Commit new files first. The push hook requires a clean checkout.

The first run downloads [SonarAnalyzer.CSharp](https://www.nuget.org/packages/SonarAnalyzer.CSharp)
from NuGet into `artifacts/sonar-dotnet`. Each run checks the archive's SHA-256 before extraction.
The archive includes the Sonar Source-Available License v1.0 and third-party notices.
The analyzer runs only during this check and stays out of project dependencies and shipped packages.
The check uses Git, curl, the .NET SDK and either tar on macOS and Windows or unzip on Linux.
It needs no SonarQube credentials and sends no code or reports to SonarQube.

When C# files change, the check rebuilds the Release solution with locked dependencies and
reads each project's SARIF report. It writes intermediate files, examples and binaries to
a temporary directory under `artifacts/sonar-dotnet` and deletes it after the check.
The compiler records warnings for old and new code alike. The ordinary release build
uses separate output and still treats warnings as errors. A missing project report,
a failed analyzer or an inactive complexity rule fails the local check.

A finding counts when its reported range or a related location in the same file intersects
a changed line. This includes complexity findings on an unchanged declaration when a branch
inside the method changed. The check blocks the following findings.

- Diagnostics from the solution's existing analyzers, including compiler suggestions.
- For product code, Sonar Way rules for bugs, vulnerabilities, security hotspots,
  critical and blocker issues, and asynchronous calls (S6966).
- Under `tests/`, Sonar Way rules specific to test code. This includes the fixture hosts.
  The published `Portaqor.Testing` library under `src/` uses product rules.

Review the other findings in `artifacts/sonar-dotnet/advisory.txt`. The local selection
uses the pinned analyzer's rule and scope metadata to approximate the hosted extended profile.
Server settings, issue history and changes with no diagnostic location on an edited line
can produce different results. Coverage, duplication and hotspot review remain server checks.

When upgrading [the server analyzers](sonar-analyzers.sh), update the version and NuGet archive
digest in [the launcher](sonar-dotnet.mjs). Check [the rule settings](sonar-dotnet.globalconfig)
against the new analyzer's Sonar Way rules that are disabled by default.
Run `node --test eng/sonar-dotnet.test.mjs` and replay a known failing change before pushing.
