using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MelonLoader;
using Entanglement.Network;
using Entanglement.UI;

namespace Entanglement.Sync {
    // Only the local wrist menu can request a load. No network message runs code.
    internal static class RuntimeMods {
        static readonly HashSet<string> known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly Queue<string> pending = new Queue<string>();
        static bool initialized;
        sealed class Candidate {
            public ThunderstorePackage package;
            public string hash;
        }
        static readonly Dictionary<string, Candidate> installed = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);

        public static void Installed(ThunderstorePackage package, Dictionary<string,string> files) {
            if (files == null) return;
            foreach (var item in files)
                if (!known.Contains(item.Key))
                    installed[item.Key] = new Candidate { package = package, hash = item.Value };
        }

        public static string Hash(Stream input) {
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(input));
        }

        public static bool RestartRequired { get; private set; }

        public static void Initialize() {
            known.UnionWith(Directory.GetFiles(MelonHandler.ModsDirectory, "*.dll"));
            initialized = true;
        }

        public static IEnumerable<string> Candidates() {
            if (!initialized || RestartRequired || Thunderstore.IsBusy) yield break;
            foreach (var pair in installed)
                if (!known.Contains(pair.Key) && File.Exists(pair.Key) && ThunderstoreIndex.IsCodeMod(pair.Value.package))
                    yield return pair.Key;
        }

        public static string Label(string path) {
            var p = installed[path].package;
            return p.author + "/" + p.name + " " + p.version;
        }

        public static void Request(string path) {
            if (RestartRequired) { GameNotify.Show("Restart BONEWORKS before starting more mods.", 6f); return; }
            if (installed.ContainsKey(path) && !known.Contains(path) && ThunderstoreIndex.IsCodeMod(installed[path].package)
                && !pending.Contains(path)) pending.Enqueue(path);
        }

        // Called after Thunderstore.Tick, outside UI callbacks and on the Unity thread.
        public static void Tick() {
            if (!initialized || Thunderstore.IsBusy || SceneLoader.loading || RestartRequired) return;
            if (pending.Count == 0) return;
            string path = pending.Dequeue();
            if (!Candidates().Contains(path)) return;
            Start(path);
        }

        static void Start(string path) {
            bool registering = false;
            try {
                using (var input = File.OpenRead(path))
                    if (Hash(input) != installed[path].hash)
                        throw new InvalidDataException("DLL changed after installation");
                string id;
                // Inspect metadata before registration. Use the Cecil bundled with ML 0.5.4.
                using (var file = Mono.Cecil.AssemblyDefinition.ReadAssembly(path)) {
                    id = file.Name.Name;
                    var info = file.CustomAttributes.SingleOrDefault(a => a.AttributeType.FullName == typeof(MelonInfoAttribute).FullName);
                    var type = info == null ? null : info.ConstructorArguments[0].Value as Mono.Cecil.TypeReference;
                    var parent = type == null ? null : file.MainModule.GetType(type.FullName)?.BaseType;
                    for (int i = 0; i < 32 && parent != null && parent.FullName != typeof(MelonMod).FullName; i++)
                        parent = file.MainModule.GetType(parent.FullName)?.BaseType;
                    if (parent == null || parent.FullName != typeof(MelonMod).FullName)
                        throw new InvalidOperationException("Only standalone MelonMods can start here");
                    if (MelonHandler.IsMelonAlreadyLoaded((string)info.ConstructorArguments[1].Value) ||
                        AppDomain.CurrentDomain.GetAssemblies().Any(a => string.Equals(a.GetName().Name, id, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException("Already loaded");
                }
                registering = true;
                EntangleLogger.Log("[RuntimeMods] Registering " + id);
                MelonHandler.LoadFromFile(path);
                var mod = MelonHandler.Mods.Single(m => m.Assembly.GetName().Name == id);
                // 0.5.4 registers the mod but only runs these callbacks during normal startup.
                if (!mod.Assembly.IsDefined(typeof(HarmonyDontPatchAllAttribute), false))
                    mod.HarmonyInstance.PatchAll(mod.Assembly);
                RegisterTypeInIl2Cpp.RegisterAssembly(mod.Assembly);
                mod.OnApplicationStart();
                mod.OnApplicationLateStart();
                var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                if (scene.isLoaded) {
#pragma warning disable 618
                    mod.OnLevelWasLoaded(scene.buildIndex);
                    mod.OnSceneWasLoaded(scene.buildIndex, scene.name);
                    mod.OnLevelWasInitialized(scene.buildIndex);
                    mod.OnSceneWasInitialized(scene.buildIndex, scene.name);
#pragma warning restore 618
                }
                known.Add(path);
                EntangleLogger.Log("[RuntimeMods] Started " + mod.Info.Name);
                GameNotify.Show("Started " + mod.Info.Name, 5f);
            }
            catch (Exception ex) {
                // Mono cannot reliably undo partial registration or arbitrary startup code.
                RestartRequired = registering;
                known.Add(path);
                EntangleLogger.Warn("[RuntimeMods] " + Path.GetFileName(path) + ": " + ex);
                if (registering) DownloadGate.CancelDeferredJoin(null);
                GameNotify.Show(Path.GetFileName(path) + (registering
                    ? " failed during startup. Restart BONEWORKS and check the log."
                    : " is not eligible for live loading. Check the log."), 9f);
            }
        }
    }
}
