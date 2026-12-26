// The MSBuild task of DocExamples.csproj. It runs inside the build, so it uses only what MSBuild brings: netstandard, without a JSON reader.
// DocExampleTests parses the JSON of all documents.
//
// A document's C# blocks go into one namespace, DocExamples.<Name>. Without a comment before it, a block is what it looks like: a program
// (it has WebApplication.CreateBuilder), a file (it has using directives or implements IPortaqorModule), or a fragment of a registration
// (lines that start with "p." or "var " go into a module, lines that start with "public " are types beside it). A comment on the line before
// the block says otherwise:
//   <!-- example: file Name.cs -->   a file of the program of this document
//   <!-- example: in-program -->     lines that the reader adds inside AddPortaqor of the program
//   <!-- example: services -->       lines that the reader adds before builder.Build()
//   <!-- example: endpoints -->      lines that the reader adds after app.MapPortaqor()
//   <!-- example: settings x -->     JSON that the reader merges into the file x.json; the blocks of one name become x.1.json, x.2.json and
//                                    so on, which the configuration merges in this order, as the reader does by hand
//   <!-- example: none -->           not checked
// Every other JSON block with a "Portaqor" section becomes a settings file of its own: settings-1.1.json, settings-2.1.json and so on.
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

public class ExtractExamples : Task
{
    [Required] public ITaskItem[] Documents { get; set; }
    [Required] public string Directory { get; set; }
    [Output] public ITaskItem[] Sources { get; set; }
    [Output] public ITaskItem[] Settings { get; set; }

    private const string FragmentUsings = "using System.ComponentModel.DataAnnotations;\nusing System.Net.Http.Json;\nusing System.Text.Json.Serialization;\nusing Portaqor;\n";

    private sealed class Block
    {
        public string Language;
        public string Code;
        public string Marker;
        public int Line;
    }

    public override bool Execute()
    {
        var sources = new List<ITaskItem>();
        var settings = new List<ITaskItem>();
        var programs = new List<string>();
        var fragments = new List<string>();
        foreach (var item in Documents.OrderBy(d => d.ItemSpec, System.StringComparer.Ordinal))
        {
            var path = item.GetMetadata("FullPath");
            var name = string.Concat(Path.GetFileNameWithoutExtension(path).Split('-').Select(w => char.ToUpperInvariant(w[0]) + w.Substring(1)));
            var blocks = Read(path);
            var files = new List<(string File, string Code, Block Block)>();
            var modules = new List<string>();
            var parts = new Dictionary<string, List<string>>();
            var inProgram = new StringBuilder();
            var services = new StringBuilder();
            var endpoints = new StringBuilder();
            string program = null;
            Block programBlock = null;
            var numbered = 0;
            foreach (var block in blocks)
            {
                var marker = block.Marker;
                if (marker == "none") continue;
                if (block.Language == "json")
                {
                    var file = marker != null && marker.StartsWith("settings ", System.StringComparison.Ordinal) ? marker.Substring("settings ".Length).Trim()
                        : marker == null && Regex.IsMatch(block.Code, "\"Portaqor\"\\s*:") ? "settings-" + ++numbered : null;
                    if (file == null) continue;
                    if (!parts.TryGetValue(file, out var list)) parts[file] = list = new List<string>();
                    list.Add(block.Code);
                    continue;
                }

                if (block.Language != "csharp") continue;
                if (marker == "in-program") { inProgram.Append(Located(path, block)); continue; }
                if (marker == "services") { services.Append(Located(path, block)); continue; }
                if (marker == "endpoints") { endpoints.Append(Located(path, block)); continue; }
                string given = marker != null && marker.StartsWith("file ", System.StringComparison.Ordinal) ? marker.Substring(5).Trim() : null;
                if (marker != null && given == null) { Error(path, block.Line, "Unknown example marker: " + marker); continue; }
                if (block.Code.Contains("WebApplication.CreateBuilder"))
                {
                    if (program != null) Error(path, block.Line, "A document can have only one program.");
                    program = block.Code;
                    programBlock = block;
                }
                else if (given != null || block.Code.Contains(": IPortaqorModule") || Regex.IsMatch(block.Code, "^using [\\w.]+;", RegexOptions.Multiline))
                {
                    files.Add((given ?? "Block" + block.Line + ".cs", block.Code, block));
                }
                else
                {
                    var body = new StringBuilder();
                    var types = new StringBuilder();
                    var to = body;
                    var line = block.Line;
                    foreach (var row in block.Code.TrimEnd('\n').Split('\n'))
                    {
                        line++;
                        var next = Regex.IsMatch(row, "^(p\\.|var )") ? body : row.StartsWith("public ", System.StringComparison.Ordinal) ? types : to;
                        if (next != to || line == block.Line + 1) next.Append("#line " + line + " \"" + path + "\"\n");
                        to = next;
                        to.Append(row).Append('\n');
                    }

                    var module = "Fragment" + block.Line;
                    modules.Add(module);
                    files.Add((module + ".cs", FragmentUsings + types + "#line default\ninternal sealed class " + module
                        + " : IPortaqorModule\n{\n    public void Register(PortaqorBuilder p)\n    {\n" + body + "#line default\n    }\n}\n", null));
                }
            }

            var folder = Path.Combine(Directory, name);
            if (program != null)
            {
                var usings = new StringBuilder();
                var rest = new StringBuilder();
                var line = programBlock.Line;
                var inUsings = true;
                foreach (var row in program.TrimEnd('\n').Split('\n'))
                {
                    line++;
                    if (inUsings && (row.StartsWith("using ", System.StringComparison.Ordinal) || row.Trim().Length == 0)) { usings.Append(row).Append('\n'); continue; }
                    if (inUsings) rest.Append("#line " + line + " \"" + path + "\"\n");
                    inUsings = false;
                    if (row.Contains("builder.Build()")) rest.Append("#line default\n" + services + "#line " + line + " \"" + path + "\"\n");
                    rest.Append(row).Append('\n');
                    if (row.Contains("WebApplication.CreateBuilder")) rest.Append("#line default\nDocExamples.Harness.Configure(builder);\n#line " + (line + 1) + " \"" + path + "\"\n");
                }

                var code = rest.ToString();
                // Inside AddPortaqor: the fragments of the harness, and what the reader adds there.
                const string Opening = "AddPortaqor\\((\\w+) =>[^{]*\\{[ \\t]*\\n";
                var opening = Regex.Match(code, Opening);
                var inDocument = Regex.Match(program, Opening);
                if (!opening.Success || !inDocument.Success) Error(path, programBlock.Line, "The program needs AddPortaqor(p => { with nothing after the brace.");
                else
                {
                    var next = programBlock.Line + 1 + program.Substring(0, inDocument.Index + inDocument.Length).Count(c => c == '\n');
                    code = code.Insert(opening.Index + opening.Length, "#line default\nDocExamples.Harness.Add(" + opening.Groups[1].Value + ");\n" + inProgram + "#line " + next + " \"" + path + "\"\n");
                }

                if (endpoints.Length > 0) code = Regex.Replace(code, "(app\\.MapPortaqor\\(\\);[ \\t]*\\n)", m => m.Value + endpoints + "#line default\n");
                Write(sources, Path.Combine(folder, "Program.cs"), usings + "namespace DocExamples." + name + ";\n\ninternal static class Program\n{\n    public static async Task<int> RunAsync(string[] args)\n    {\n"
                    + code + "#line default\n    }\n}\n");
                programs.Add(name);
            }
            else if (inProgram.Length + services.Length + endpoints.Length > 0)
            {
                Log.LogError(null, null, null, path, 0, 0, 0, 0, "The document adds lines to a program, but it has no program.");
            }

            foreach (var (file, code, _) in files)
            {
                var usings = new StringBuilder();
                var rows = code.TrimEnd('\n').Split('\n');
                var first = 0;
                while (first < rows.Length && (Regex.IsMatch(rows[first], "^using [\\w.]+;") || rows[first].Trim().Length == 0)) usings.Append(rows[first++]).Append('\n');
                var body = string.Join("\n", rows.Skip(first)) + "\n";
                if (!Regex.IsMatch(body, "^namespace ", RegexOptions.Multiline)) body = "namespace DocExamples." + name + ";\n\n" + body;
                Write(sources, Path.Combine(folder, Path.ChangeExtension(file, ".cs")), usings + body);
            }

            if (modules.Count > 0) fragments.Add(name);
            if (modules.Count > 0)
            {
                Write(sources, Path.Combine(folder, "Fragments.cs"), "namespace DocExamples." + name + ";\n\ninternal static class Fragments\n{\n    public static void Add(Portaqor.PortaqorBuilder p)\n    {\n"
                    + string.Concat(modules.Select(m => "        p.Add<" + m + ">();\n")) + "    }\n}\n");
            }

            foreach (var pair in parts)
            {
                for (var i = 0; i < pair.Value.Count; i++)
                {
                    var file = Path.Combine(folder, pair.Key + "." + (i + 1) + ".json");
                    Write(null, file, pair.Value[i]);
                    var setting = new TaskItem(file);
                    setting.SetMetadata("Document", name);
                    settings.Add(setting);
                }
            }
        }

        Write(sources, Path.Combine(Directory, "Programs.cs"), "namespace DocExamples;\n\ninternal static partial class Harness\n{\n"
            + "    private static readonly Dictionary<string, Func<string[], Task<int>>> Programs = new()\n    {\n"
            + string.Concat(programs.Select(p => "        [\"" + p + "\"] = " + p + ".Program.RunAsync,\n")) + "    };\n\n"
            + "    private static readonly Dictionary<string, Action<Portaqor.PortaqorBuilder>> Fragments = new()\n    {\n"
            + string.Concat(fragments.Select(f => "        [\"" + f + "\"] = " + f + ".Fragments.Add,\n")) + "    };\n}\n");
        Sources = sources.ToArray();
        Settings = settings.ToArray();
        return !Log.HasLoggedErrors;
    }

    private void Error(string path, int line, string message) => Log.LogError(null, null, null, path, line, 0, 0, 0, message);

    private static string Located(string path, Block block) => "#line " + (block.Line + 1) + " \"" + path + "\"\n" + block.Code + "#line default\n";

    private static List<Block> Read(string path)
    {
        var rows = File.ReadAllText(path).Replace("\r\n", "\n").Split('\n');
        var blocks = new List<Block>();
        string marker = null;
        for (var i = 0; i < rows.Length; i++)
        {
            var row = rows[i].TrimStart();
            var comment = Regex.Match(row, "^<!-- example: (.+?) -->$");
            if (comment.Success) { marker = comment.Groups[1].Value; continue; }
            if (row.StartsWith("```", System.StringComparison.Ordinal))
            {
                var indent = rows[i].Length - row.Length;
                var block = new Block { Language = row.Substring(3).Trim(), Marker = marker, Line = i + 1 };
                var code = new StringBuilder();
                for (i++; i < rows.Length && !rows[i].TrimStart().StartsWith("```", System.StringComparison.Ordinal); i++)
                    code.Append(rows[i].Length >= indent ? rows[i].Substring(indent) : rows[i].TrimStart()).Append('\n');
                block.Code = code.ToString();
                blocks.Add(block);
            }

            if (row.Length > 0) marker = null;
        }

        return blocks;
    }

    // A file is only written when it changes, so that an unchanged document does not compile again.
    private static void Write(List<ITaskItem> items, string file, string content)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(file));
        if (!File.Exists(file) || File.ReadAllText(file) != content) File.WriteAllText(file, content);
        items?.Add(new TaskItem(file));
    }
}
