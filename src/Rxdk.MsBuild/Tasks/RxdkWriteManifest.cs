using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Rxdk.MsBuild.Tasks
{
    // Writes an rxdk.project.json from evaluated MSBuild project settings. Configs holds one item
    // per configuration (ItemSpec is its name), carrying that configuration's settings as metadata.
    // With SingleConfiguration the file describes just that one; otherwise settings that are the
    // same in every configuration go at the top level and the rest under "configurations".
    public class RxdkWriteManifest : Task
    {
        [Required] public string OutputFile { get; set; }
        [Required] public string Name { get; set; }
        [Required] public string ProjectDirectory { get; set; }
        public ITaskItem[] Configs { get; set; }
        public string DefaultConfiguration { get; set; }
        public bool SingleConfiguration { get; set; }

        public override bool Execute()
        {
            if (Configs == null || Configs.Length == 0)
            {
                Log.LogError("No configuration to write a manifest from.");
                return false;
            }

            var names = Configs.Select(c => c.ItemSpec).ToList();
            var perConfig = Configs.ToDictionary(c => c.ItemSpec, Fields);
            var sb = new StringBuilder();
            sb.Append("{\n  \"name\": ").Append(Quote(Name));

            if (SingleConfiguration)
            {
                foreach (var p in perConfig[names[0]])
                    sb.Append(",\n  \"").Append(p.Key).Append("\": ").Append(p.Value);
                sb.Append("\n}\n");
            }
            else
            {
                var fallback = names.Contains(DefaultConfiguration) ? DefaultConfiguration : names.Last();
                sb.Append(",\n  \"defaultConfiguration\": ").Append(Quote(fallback));

                var common = new List<KeyValuePair<string, string>>();
                foreach (var key in names.SelectMany(n => perConfig[n]).Select(p => p.Key).Distinct())
                {
                    var values = names.Select(n => perConfig[n].FirstOrDefault(p => p.Key == key).Value).Distinct().ToList();
                    if (values.Count == 1 && values[0] != null)
                        common.Add(new KeyValuePair<string, string>(key, values[0]));
                }
                foreach (var p in common)
                    sb.Append(",\n  \"").Append(p.Key).Append("\": ").Append(p.Value);

                sb.Append(",\n  \"configurations\": {");
                var first = true;
                foreach (var name in names)
                {
                    var own = perConfig[name].Where(p => common.All(c => c.Key != p.Key)).ToList();
                    sb.Append(first ? "\n" : ",\n").Append("    ").Append(Quote(name)).Append(": {");
                    sb.Append(string.Join(",", own.Select(p => "\n      \"" + p.Key + "\": " + p.Value)));
                    sb.Append(own.Count > 0 ? "\n    }" : "}");
                    first = false;
                }
                sb.Append("\n  }\n}\n");
            }

            var json = sb.ToString();
            var path = Path.GetFullPath(OutputFile);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            if (!File.Exists(path) || File.ReadAllText(path) != json)
            {
                File.WriteAllText(path, json);
                Log.LogMessage(MessageImportance.High, "Wrote " + path);
            }
            return true;
        }

        private List<KeyValuePair<string, string>> Fields(ITaskItem config)
        {
            var fields = new List<KeyValuePair<string, string>>();
            void Add(string key, string json) => fields.Add(new KeyValuePair<string, string>(key, json));
            string Get(string key) => (config.GetMetadata(key) ?? "").Trim();
            void AddList(string key, IEnumerable<string> values)
            {
                var list = values.Distinct().ToList();
                if (list.Count > 0) Add(key, Array(list));
            }
            bool Is(string key, string value) => string.Equals(Get(key), value, StringComparison.OrdinalIgnoreCase);

            var kind = Is("ConfigurationType", "StaticLibrary") ? "library"
                     : Is("ConfigurationType", "DebuggerExtension") ? "dxt" : null;
            if (kind != null) Add("type", Quote(kind));
            var debug = Is("UseDebugLibraries", "true");
            Add("configuration", Quote(debug ? "debug" : "release"));
            Add("sources", Array(Split(Get("Sources")).Select(Portable).ToList()));
            AddList("resources", Split(Get("Resources")).Select(Portable));

            if (kind != "library")
            {
                var libraries = Split(Get("LibraryDependencies")).ToList();
                // libcompat is linked whole-archive through the linker's own options.
                foreach (Match group in Regex.Matches(Get("LinkOptions"), @"--whole-archive\s(.*?)-Wl,--no-whole-archive"))
                    foreach (Match lib in Regex.Matches(group.Groups[1].Value, @"-l(\S+)"))
                        libraries.Add(lib.Groups[1].Value);
                AddList("libraries", libraries.Select(l => l.EndsWith(".lib", StringComparison.OrdinalIgnoreCase) ? l : l + ".lib"));
                AddList("libraryPaths", Split(Get("LibraryPaths")).Select(Portable));
                AddList("additionalLibraries", Split(Get("AdditionalLibraries")).Select(Portable));
            }

            AddList("publicIncludePaths", Split(Get("PublicIncludePaths")).Select(Portable));
            AddList("includePaths", Split(Get("IncludePaths")).Select(Portable));
            // NDEBUG is the toolset's own, not the project's.
            AddList("defines", Split(Get("Defines")).Where(d => debug || d != "NDEBUG"));
            AddList("compileFlags", Get("CompileFlags").Split(new[] { ' ', ';' }, StringSplitOptions.RemoveEmptyEntries));
            var standard = Get("CppStandard");
            if (standard.Length > 0 && standard != "c++23") Add("cppStandard", Quote(standard));
            if (Is("Exceptions", "Disabled") || Is("Exceptions", "false")) Add("exceptions", "false");
            if (Is("Builtins", "true")) Add("builtins", "true");
            AddList("projectReferences", Split(Get("ProjectReferences")).Select(p => Portable(p).TrimEnd('/')));

            // The toolset always stages "Media", whether or not the project has one.
            AddList("deployPaths", Split(Get("DeployPaths")).Select(Portable)
                .Where(p => p != "Media" || Directory.Exists(Path.Combine(ProjectDirectory, p))));

            var embeds = Split(Get("Embed")).Select(e => e.Split('|'))
                .Select(e => "{ \"path\": " + Quote(Portable(e[0])) + ", \"name\": " +
                             Quote(e.Length > 1 && e[1].Length > 0 ? e[1] : Portable(e[0])) + " }").ToList();
            if (embeds.Count > 0) Add("embed", "[" + string.Join(", ", embeds) + "]");

            if (kind == null)
            {
                Add("createIso", Is("CreateIso", "false") ? "false" : "true");
                Add("forceCopy", Is("ForceCopy", "true") ? "true" : "false");
            }

            if (kind != "library")
            {
                var image = new List<string>();
                void Number(string key, string name)
                {
                    if (long.TryParse(Get(name), out var number) && number != 0) image.Add("\"" + key + "\": " + number);
                }
                void Flag(string key, string name)
                {
                    if (Get(name).Length > 0) image.Add("\"" + key + "\": " + (Is(name, "true") ? "true" : "false"));
                }
                void Text(string key, string name)
                {
                    if (Get(name).Length > 0) image.Add("\"" + key + "\": " + Quote(Portable(Get(name))));
                }
                Number("stackSize", "StackSize");
                Flag("debug", "ImageDebug");
                Flag("noLogo", "NoLogo");
                Flag("noLibWarn", "NoLibWarn");
                Flag("limitMemory", "LimitMemory");
                Flag("dontModifyHardDisk", "DontModifyHardDisk");
                Flag("dontMountUtilityDrive", "DontMountUtilityDrive");
                Flag("formatUtilityDrive", "FormatUtilityDrive");
                Number("utilityDriveClusterSize", "UtilityDriveClusterSize");
                var noPreload = Split(Get("NoPreload")).ToList();
                if (noPreload.Count > 0) image.Add("\"noPreload\": " + Array(noPreload));
                foreach (var name in new[] { "TestId", "TestAltId", "TestRegion", "TestRatings", "TestMediaTypes",
                                             "TestLanKey", "TestSignKey", "TestName", "TestVersion", "TitleInfo",
                                             "TitleImage", "DefaultSaveImage" })
                    Text(char.ToLowerInvariant(name[0]) + name.Substring(1), name);
                if (image.Count > 0) Add("imageBuild", "{ " + string.Join(", ", image) + " }");
            }

            Add("outputDir", Quote("out/" + config.ItemSpec));
            return fields;
        }

        private static IEnumerable<string> Split(string value) =>
            value.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                 .Select(x => x.Trim()).Where(x => x.Length > 0);

        // Forward slashes, and relative where a property expanded to a path inside the project.
        private string Portable(string path)
        {
            var root = Path.GetFullPath(ProjectDirectory).TrimEnd('\\', '/') + "\\";
            var value = path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? path.Substring(root.Length) : path;
            return value.Replace('\\', '/');
        }

        private static string Array(IEnumerable<string> items) => "[" + string.Join(", ", items.Select(Quote)) + "]";

        private static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }
}
