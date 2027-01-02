using Microsoft.Build.Framework;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Rxdk.MsBuild.Tasks
{
    /// <summary>
    /// Compiles a project's sources with several clang processes at once. Each item's metadata is
    /// handed to its own <see cref="RxdkCompile"/>, so the command line, the up-to-date check and
    /// the diagnostics are exactly those of a single-file compile. (Microsoft's MultiToolTask
    /// cannot do this: it adds the MSVC/Windows SDK include directories to the command line.)
    /// </summary>
    public class RxdkCompileAll : RxdkCompilerTask, ICancelableTask
    {
        /// <summary>Most clang processes to run at once; 0 or unset = one per logical processor.</summary>
        public virtual int MaxJobs { get; set; }

        private volatile bool _stop;

        public void Cancel() => _stop = true;

        public override bool Execute()
        {
            if (Sources == null || Sources.Length == 0)
                return true;

            // Checked once here, so a missing toolchain is one error and not one per source.
            if (ResolveLlvmRoot() == null)
                return false;

            // Items that name the same object file stay on one worker, in project order.
            var groups = new ConcurrentQueue<List<RxdkCompile>>(
                Sources.Select(CreateCompile)
                       .GroupBy(c => c.ObjectFileName ?? c.Sources[0].ItemSpec, StringComparer.OrdinalIgnoreCase)
                       .Select(g => g.ToList()));

            var jobs = Math.Min(MaxJobs > 0 ? MaxJobs : Environment.ProcessorCount, groups.Count);
            var failed = false;

            // Dedicated threads: each one spends its life waiting on clang, which would starve the
            // thread pool that delivers clang's output.
            var workers = new Thread[jobs];
            for (var i = 0; i < jobs; i++)
            {
                workers[i] = new Thread(() =>
                {
                    // As a one-file-at-a-time build does, start nothing new after a failure.
                    while (!_stop && groups.TryDequeue(out var group))
                        foreach (var compile in group)
                        {
                            if (_stop) break;
                            try
                            {
                                if (compile.Execute()) continue;
                            }
                            catch (Exception e)
                            {
                                Log.LogErrorFromException(e, showStackTrace: true);
                            }
                            failed = true;
                            _stop = true;
                        }
                });
                workers[i].Start();
            }
            foreach (var worker in workers)
                worker.Join();

            return !failed && !_stop;
        }

        /// <summary>The single-file compile for one item. An empty metadata value leaves the
        /// property unset, as an empty task attribute does.</summary>
        private RxdkCompile CreateCompile(ITaskItem item)
        {
            var c = new RxdkCompile { BuildEngine = BuildEngine, HostObject = HostObject, Sources = new[] { item } };

            Text(item, "Optimization", v => c.Optimization = v);
            Text(item, "DebugInfo", v => c.DebugInfo = v);
            List(item, "AdditionalIncludeDirectories", v => c.AdditionalIncludeDirectories = v);
            Text(item, "ObjectFileName", v => c.ObjectFileName = v);
            Text(item, "WarningLevel", v => c.WarningLevel = v);
            Bool(item, "TreatWarningAsError", v => c.TreatWarningAsError = v);
            Bool(item, "Verbose", v => c.Verbose = v);
            Bool(item, "OmitFramePointers", v => c.OmitFramePointers = v);
            Bool(item, "FunctionLevelLinking", v => c.FunctionLevelLinking = v);
            Bool(item, "DataLevelLinking", v => c.DataLevelLinking = v);
            Bool(item, "RuntimeTypeInfo", v => c.RuntimeTypeInfo = v);
            Bool(item, "Builtins", v => c.Builtins = v);
            Text(item, "ExceptionHandling", v => c.ExceptionHandling = v);
            Text(item, "CLanguageStandard", v => c.CLanguageStandard = v);
            Text(item, "CppLanguageStandard", v => c.CppLanguageStandard = v);
            List(item, "PreprocessorDefinitions", v => c.PreprocessorDefinitions = v);
            List(item, "UndefinePreprocessorDefinitions", v => c.UndefinePreprocessorDefinitions = v);
            Bool(item, "UndefineAllPreprocessorDefinitions", v => c.UndefineAllPreprocessorDefinitions = v);
            Text(item, "PrecompiledHeaderCompileAs", v => c.PrecompiledHeaderCompileAs = v);
            Text(item, "CompileAs", v => c.CompileAs = v);
            List(item, "ForcedIncludeFiles", v => c.ForcedIncludeFiles = v);
            Text(item, "AdditionalOptions", v => c.AdditionalOptions = v);
            return c;
        }

        private static void Text(ITaskItem item, string name, Action<string> set)
        {
            var value = item.GetMetadata(name);
            if (!string.IsNullOrEmpty(value)) set(value);
        }

        /// <summary>Split as MSBuild splits a list attribute: on the ';' still unescaped, so an
        /// escaped one (%3B) stays inside its entry.</summary>
        private static void List(ITaskItem item, string name, Action<string[]> set)
        {
            var escaped = item is ITaskItem2 item2 ? item2.GetMetadataValueEscaped(name) : item.GetMetadata(name);
            var values = (escaped ?? "").Split(';')
                .Select(v => v.Trim())
                .Where(v => v.Length > 0)
                .Select(Uri.UnescapeDataString)
                .ToArray();
            if (values.Length > 0) set(values);
        }

        private void Bool(ITaskItem item, string name, Action<bool> set)
        {
            var value = item.GetMetadata(name);
            if (string.IsNullOrEmpty(value)) return;
            switch (value.Trim().ToLowerInvariant())
            {
                case "true": case "on": case "yes": set(true); break;
                case "false": case "off": case "no": set(false); break;
                default: throw new ArgumentException($"{item.ItemSpec}: {name} is '{value}', not true or false.");
            }
        }
    }
}
