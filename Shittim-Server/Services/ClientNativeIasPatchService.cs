using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueArchiveAPI.Configuration;

namespace Shittim_Server.Services
{
    public class ClientNativeIasPatchService : IHostedService
    {
        private const string DefaultPatchHost = "127.0.0.1";

        private static readonly Encoding Ascii = Encoding.ASCII;

        private static readonly StringPatchDefinition[] NativeStringPatches =
        [
            new("ias-live-full-base", true, "/ias/live/public", "", 44, PatchPadding.Null,
            [
                "https://public.api.nexon.com/ias/live/public",
                "http://192.168.20.1:5000/ias/live/public/xxx"
            ]),
            // stamp copies the base at its shipped length, and the server matches stamp calls by their endpoint suffix.
            new("stamp-live-full-base", true, "/stamp/live", "", 40, PatchPadding.PathSegment,
            [
                "https://public.api.nexon.com/stamp/live"
            ], SearchRoute: false)
        ];

        private static readonly ModulePatchDefinition[] Modules =
        [
            new(
                "gamescale",
                "gamescale.core.dll",
                "SHITTIM_AUTO_PATCH_GAMESCALE_IAS",
                () => Config.Instance.ServerConfiguration.AutoPatchClientGamescaleIas,
                "SHITTIM_CLIENT_GAMESCALE_CORE_PATH",
                () => Config.Instance.ServerConfiguration.ClientGamescaleCorePath,
                () =>
                [
                    SteamGameLocator.CombineGamePath(Path.Combine("BlueArchive_Data", "Plugins", "x86_64", "gamescale.core.dll")) ?? ""
                ],
                NativeStringPatches)
        ];

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true
        };

        private readonly ILogger<ClientNativeIasPatchService> logger;
        private readonly List<ModulePatchState> patchStates = [];

        public ClientNativeIasPatchService(ILogger<ClientNativeIasPatchService> logger)
        {
            this.logger = logger;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            var target = GetPatchTarget();

            foreach (var module in Modules)
            {
                if (!IsEnabled(module))
                {
                    RestoreDisabledModule(module);
                    continue;
                }

                try
                {
                    var path = GetModulePath(module);
                    if (string.IsNullOrWhiteSpace(path))
                    {
                        logger.LogWarning("{ModuleName} IAS auto-patch is enabled, but no path was configured", module.DisplayName);
                        continue;
                    }

                    if (!File.Exists(path))
                    {
                        logger.LogWarning("{ModuleName} file not found: {ModulePath}", module.DisplayName, path);
                        continue;
                    }

                    var state = PatchModule(module, path, target);
                    if (state != null)
                        patchStates.Add(state);
                }
                catch (Exception ex)
                {
                    // Half the modules routed at the loopback server and half still pointing at nexon.com is worse than none of them: the client gets far enough to look like it is working and then fails somewhere unrelated to the module that actually broke. Put the ones that did patch back and leave the install alone.
                    logger.LogError(ex, "Failed to patch {ModuleName} IAS routing; rolling back the modules already patched", module.DisplayName);

                    foreach (var patched in patchStates.AsEnumerable().Reverse())
                    {
                        try
                        {
                            RestoreModule(patched);
                        }
                        catch (Exception restoreEx)
                        {
                            logger.LogError(restoreEx, "Failed to roll back {ModuleName} IAS routing", patched.DisplayName);
                        }
                    }

                    patchStates.Clear();
                    return Task.CompletedTask;
                }
            }

            return Task.CompletedTask;
        }

        private void RestoreDisabledModule(ModulePatchDefinition module)
        {
            try
            {
                var path = GetModulePath(module);
                if (string.IsNullOrWhiteSpace(path))
                {
                    logger.LogInformation("{ModuleName} IAS patch disabled", module.DisplayName);
                    return;
                }

                var statePath = GetStatePath(path);
                var state = LoadState(statePath);
                if (state == null)
                {
                    logger.LogInformation("{ModuleName} IAS patch disabled", module.DisplayName);
                    return;
                }

                logger.LogInformation("{ModuleName} IAS patch disabled; restoring existing patch state: {StatePath}", module.DisplayName, statePath);
                state.ModulePath = path;
                RestoreModule(state);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to restore disabled {ModuleName} IAS routing", module.DisplayName);
            }
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            foreach (var state in patchStates.AsEnumerable().Reverse())
            {
                try
                {
                    RestoreModule(state);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to restore {ModuleName} IAS routing", state.DisplayName);
                }
            }

            return Task.CompletedTask;
        }

        private ModulePatchState PatchModule(ModulePatchDefinition module, string path, IasPatchTarget target)
        {
            var statePath = GetStatePath(path);
            var existingState = LoadState(statePath);
            var data = File.ReadAllBytes(path);
            var activePatches = new List<PatchResult>();

            if (existingState != null && !DescribesModule(existingState, data))
            {
                logger.LogInformation("{ModuleName} is not the build its IAS patch state was written for, starting a new one: {ModulePath}", module.DisplayName, path);
                existingState = null;
            }

            // Servers that carried the hash across a Steam update left the old build's original in state that now describes the new one. A file still byte for byte what we last wrote can only restore to one thing, so work that out instead of trusting the record.
            if (existingState?.PatchedSha256 is { Length: > 0 } last && last == Sha256(data))
            {
                var unpatched = (byte[])data.Clone();
                foreach (var entry in existingState.Patches)
                    Convert.FromBase64String(entry.Original).CopyTo(unpatched, entry.Offset);
                existingState.OriginalSha256 = Sha256(unpatched);
            }

            foreach (var definition in module.StringPatches)
            {
                var results = ResolveStringPatch(module, data, existingState, definition, target);
                if (results.Count == 0)
                    logger.LogWarning("{ModuleName} IAS patch target was not found: {PatchName}", module.DisplayName, definition.Name);

                activePatches.AddRange(results);
            }

            RestoreStalePatches(module, path, existingState, activePatches);

            if (activePatches.Count == 0)
            {
                logger.LogWarning("No {ModuleName} IAS patch targets matched: {ModulePath}", module.DisplayName, path);
                return null;
            }

            var writePlans = activePatches
                .Where(x => !x.Current.SequenceEqual(Convert.FromBase64String(x.Entry.Patched)))
                .ToList();

            logger.LogInformation("{ModuleName} IAS patch target is http://{Host}:{Port}", module.DisplayName, target.Host, target.Port);

            var state = new ModulePatchState
            {
                ModuleName = module.Name,
                DisplayName = module.DisplayName,
                ModulePath = path,
                TargetHost = target.Host,
                TargetPort = target.Port,
                // A module we are about to patch for the first time is pristine right now, so this is the hash restore has to land back on. Once a state file exists the hash it carries is the only one there is, empty included: the file in front of us is the patched one by then, and hashing it would record our own bytes as the thing to restore to and then cheerfully verify against them. State written before this field existed therefore stays unverified rather than verified against the wrong answer.
                OriginalSha256 = existingState != null ? existingState.OriginalSha256 : Sha256(data),
                Patches = activePatches.Select(x => x.Entry).ToList()
            };

            // Written before the bytes are, so an interrupted patch is still a described patch. The other order leaves a modified DLL that nothing knows how to undo, and the user finds out when Steam tells them a file failed verification.
            SaveState(statePath, state);

            var content = data;
            if (writePlans.Count > 0)
            {
                // Re-read rather than reuse data: RestoreStalePatches has been over the file since, and its work would be lost by writing back a buffer taken before it ran.
                content = File.ReadAllBytes(path);
                foreach (var plan in writePlans)
                {
                    var patched = Convert.FromBase64String(plan.Entry.Patched);
                    patched.CopyTo(content, plan.Entry.Offset);
                    logger.LogInformation(
                        "Patched {ModuleName} IAS {PatchName} at 0x{Offset:X}: {Before} -> {After}",
                        module.DisplayName,
                        plan.Entry.Name,
                        plan.Entry.Offset,
                        plan.Entry.Before,
                        plan.Entry.After);
                }

                WriteAtomic(path, content);
            }

            // Only a start that wrote the module gets to call it ours. Taking the hash of a file we left alone would adopt whatever else changed it since, and the original above would then be worked out from the tampered copy.
            state.PatchedSha256 = writePlans.Count > 0 || existingState == null ? Sha256(content) : existingState.PatchedSha256;
            SaveState(statePath, state);

            foreach (var plan in activePatches.Except(writePlans))
            {
                logger.LogInformation(
                    "{ModuleName} IAS already patched {PatchName} at 0x{Offset:X}: {After}",
                    module.DisplayName,
                    plan.Entry.Name,
                    plan.Entry.Offset,
                    plan.Entry.After);
            }

            logger.LogInformation("{ModuleName} IAS patch state saved: {StatePath}", module.DisplayName, statePath);
            return state;
        }

        // Same-directory temp plus a rename, so the module is either the file we read or the file we built and never a half-written mixture of the two. A dozen seeks into a live DLL is the shape that leaves a client Steam has to repair.
        private static void WriteAtomic(string path, byte[] content)
        {
            var temp = path + ".shittim_tmp";
            using (var stream = File.Open(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(content, 0, content.Length);
                stream.Flush(true);
            }

            File.Move(temp, path, true);
        }

        private static string Sha256(byte[] content) => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

        private void RestoreStalePatches(ModulePatchDefinition module, string path, ModulePatchState existingState, List<PatchResult> activePatches)
        {
            if (existingState?.Patches == null || existingState.Patches.Count == 0)
                return;

            var stalePatches = existingState.Patches
                .Where(existing => activePatches.All(active => active.Entry.Name != existing.Name || active.Entry.Offset != existing.Offset))
                .ToList();

            if (stalePatches.Count == 0)
                return;

            using var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            foreach (var patch in stalePatches)
            {
                var original = Convert.FromBase64String(patch.Original);
                var patched = Convert.FromBase64String(patch.Patched);

                if (patch.Offset < 0 || patch.Offset + original.Length > stream.Length)
                {
                    logger.LogWarning("Skipping stale {ModuleName} IAS restore for {PatchName}; saved offset is outside the file", module.DisplayName, patch.Name);
                    continue;
                }

                var current = new byte[original.Length];
                stream.Position = patch.Offset;
                stream.ReadExactly(current, 0, current.Length);

                if (current.SequenceEqual(original))
                    continue;

                if (!current.SequenceEqual(patched))
                {
                    logger.LogWarning("Skipping stale {ModuleName} IAS restore for {PatchName}; bytes changed after startup", module.DisplayName, patch.Name);
                    continue;
                }

                stream.Position = patch.Offset;
                stream.Write(original, 0, original.Length);
                logger.LogInformation(
                    "Restored stale {ModuleName} IAS {PatchName} at 0x{Offset:X}: {After} -> {Before}",
                    module.DisplayName,
                    patch.Name,
                    patch.Offset,
                    patch.After,
                    patch.Before);
            }

            stream.Flush(true);
        }

        private void RestoreModule(ModulePatchState state)
        {
            var path = state.ModulePath;
            if (string.IsNullOrWhiteSpace(path))
                return;

            var statePath = GetStatePath(path);
            if (!File.Exists(path))
            {
                logger.LogWarning("{ModuleName} disappeared before restore: {ModulePath}", state.DisplayName, path);
                return;
            }

            var skipped = 0;
            var reverted = 0;
            var content = File.ReadAllBytes(path);

            if (!DescribesModule(state, content))
            {
                logger.LogInformation("{ModuleName} is not the build its IAS patch state was written for, nothing to restore: {ModulePath}", state.DisplayName, path);
                File.Delete(statePath);
                return;
            }

            // Servers that carried the hash across a Steam update left the old build's original in state that now describes the new one. A file still byte for byte what we last wrote can only restore to one thing, so work that out instead of trusting the record.
            if (state.PatchedSha256 is { Length: > 0 } last && last == Sha256(content))
            {
                var unpatched = (byte[])content.Clone();
                foreach (var entry in state.Patches)
                    Convert.FromBase64String(entry.Original).CopyTo(unpatched, entry.Offset);
                state.OriginalSha256 = Sha256(unpatched);
            }

            foreach (var patch in state.Patches)
            {
                var original = Convert.FromBase64String(patch.Original);
                var patched = Convert.FromBase64String(patch.Patched);

                if (patch.Offset < 0 || patch.Offset + original.Length > content.LongLength)
                {
                    skipped++;
                    logger.LogWarning("Skipping {ModuleName} IAS restore for {PatchName}; saved offset is outside the file", state.DisplayName, patch.Name);
                    continue;
                }

                var current = Slice(content, patch.Offset, original.Length);
                if (current.SequenceEqual(original))
                    continue;

                if (!current.SequenceEqual(patched))
                {
                    skipped++;
                    logger.LogWarning("Skipping {ModuleName} IAS restore for {PatchName}; bytes changed after startup", state.DisplayName, patch.Name);
                    continue;
                }

                original.CopyTo(content, patch.Offset);
                reverted++;
                logger.LogInformation(
                    "Restored {ModuleName} IAS {PatchName} at 0x{Offset:X}: {After} -> {Before}",
                    state.DisplayName,
                    patch.Name,
                    patch.Offset,
                    patch.After,
                    patch.Before);
            }

            if (reverted > 0)
                WriteAtomic(path, content);

            // The file has to hash back to what it was before we touched it, or it is not the official client any more no matter how many individual reverts reported success. A module that only mostly matches is the one that leaves the game sat on "Unpacking game resources" until Steam verifies the files, so say which file. Saying it once is all this gets: our bytes are all back by now, so the next start cannot tell the file from a Steam update and starts over from it.
            if (state.OriginalSha256 is { Length: > 0 } expected)
            {
                var actual = Sha256(content);
                if (actual != expected)
                {
                    logger.LogError("{ModuleName} did not restore to its original contents: {ModulePath} is {Actual}, expected {Expected}. Verify the game files through Steam.",
                        state.DisplayName, path, actual, expected);
                    return;
                }
            }

            if (skipped == 0 && File.Exists(statePath))
                File.Delete(statePath);

            logger.LogInformation("Restored {ModuleName} IAS routing: {ModulePath}", state.DisplayName, path);
        }

        // A Steam update swaps the module out from under the state file. Any of our bytes still in place means this is the file we patched, however partially; otherwise only the hash can say it is the same build, and state from before the hashes has to make do with a recorded site still holding what it held.
        private static bool DescribesModule(ModulePatchState state, byte[] data)
        {
            var untouched = false;
            foreach (var patch in state.Patches)
            {
                var original = Convert.FromBase64String(patch.Original);
                if (patch.Offset < 0 || patch.Offset + original.Length > data.LongLength)
                    continue;

                var current = Slice(data, patch.Offset, original.Length);
                if (current.SequenceEqual(Convert.FromBase64String(patch.Patched)))
                    return true;

                untouched |= current.SequenceEqual(original);
            }

            if (state.OriginalSha256 is { Length: > 0 } expected)
                return Sha256(data) == expected;

            return untouched;
        }

        private List<PatchResult> ResolveStringPatch(ModulePatchDefinition module, byte[] data, ModulePatchState existingState, StringPatchDefinition definition, IasPatchTarget target)
        {
            var targetText = BuildTargetText(definition, target);
            var patched = BuildAsciiPatch(definition.Name, targetText, definition.SlotLength, definition.Padding);
            var offsets = new SortedSet<long>();

            foreach (var entry in existingState?.Patches.Where(x => x.Name.StartsWith(definition.Name, StringComparison.Ordinal)) ?? [])
            {
                if (entry.Offset >= 0 && entry.Offset + definition.SlotLength <= data.LongLength)
                    offsets.Add(entry.Offset);
            }

            // a definition that rescans by target text must not adopt a slot another definition already recorded, or it records that slot's shipped url as its own original
            var claimed = existingState?.Patches.Where(x => !x.Name.StartsWith(definition.Name, StringComparison.Ordinal)).Select(x => x.Offset).Where(x => !offsets.Contains(x)).ToHashSet() ?? [];

            var candidates = definition.SearchTargetText
                ? definition.Candidates.Append(targetText)
                : definition.Candidates;

            foreach (var candidate in candidates)
            {
                var candidateBytes = Ascii.GetBytes(candidate);
                foreach (var offset in FindAll(data, candidateBytes))
                {
                    if (offset + definition.SlotLength <= data.LongLength && IsLikelyStringStart(data, offset))
                        offsets.Add(offset);
                }
            }

            if (definition.SearchRoute)
            {
                foreach (var offset in FindRouteBasedOffsets(data, definition))
                    offsets.Add(offset);
            }

            var results = new List<PatchResult>();
            var orderedOffsets = offsets.Where(x => !claimed.Contains(x)).ToList();

            for (var i = 0; i < orderedOffsets.Count; i++)
            {
                var offset = orderedOffsets[i];
                var current = Slice(data, offset, definition.SlotLength);
                var existingEntry = FindExistingPatch(existingState, definition.Name, offset);
                var currentText = ReadAsciiSlot(current);

                if (!IsKnownStringSlot(current, existingEntry, definition, targetText, patched))
                    continue;

                results.Add(new PatchResult(new NativeIasPatchEntry
                {
                    Name = definition.Name,
                    Offset = offset,
                    Original = existingEntry?.Original ?? Convert.ToBase64String(current),
                    Patched = Convert.ToBase64String(patched),
                    Before = existingEntry?.Before ?? currentText,
                    After = targetText
                }, current));
            }

            if (results.Count > 1)
                logger.LogWarning("{ModuleName} IAS patch {PatchName} matched {MatchCount} locations", module.DisplayName, definition.Name, results.Count);

            return results;
        }

        private static string BuildTargetText(StringPatchDefinition definition, IasPatchTarget target)
        {
            var baseText = definition.IncludeScheme
                ? $"http://{target.Host}:{target.Port}{definition.Route}"
                : $"{target.Host}:{target.Port}{definition.Route}";

            var cleanText = $"{baseText}{definition.Suffix}";
            if (definition.Padding == PatchPadding.Null)
                return cleanText;

            if (cleanText.Length >= definition.SlotLength)
                throw new InvalidOperationException($"native IAS patch {definition.Name} replacement is too long: {cleanText}");

            var paddingLength = definition.SlotLength - cleanText.Length - 1;
            if (paddingLength == 0)
                return cleanText;

            return $"{baseText}/{new string('x', paddingLength - 1)}{definition.Suffix}";
        }

        private static byte[] BuildAsciiPatch(string name, string value, int length, PatchPadding padding)
        {
            var bytes = Ascii.GetBytes(value);
            if (bytes.Length > length)
                throw new InvalidOperationException($"native IAS patch {name} replacement is too long: {value}");

            if (padding == PatchPadding.PathSegment && bytes.Length != length - 1)
                throw new InvalidOperationException($"native IAS patch {name} replacement has the wrong padded length: {value}");

            var output = new byte[length];
            Array.Copy(bytes, output, bytes.Length);
            return output;
        }

        private static bool IsKnownStringSlot(byte[] current, NativeIasPatchEntry existingEntry, StringPatchDefinition definition, string targetText, byte[] patched)
        {
            if (current.SequenceEqual(patched))
                return true;

            if (existingEntry != null)
            {
                var existingOriginal = Convert.FromBase64String(existingEntry.Original);
                var existingPatched = Convert.FromBase64String(existingEntry.Patched);
                if (current.SequenceEqual(existingOriginal) || current.SequenceEqual(existingPatched))
                    return true;
            }

            var text = ReadAsciiSlot(current);
            if (text == targetText || definition.Candidates.Any(candidate => text == candidate))
                return true;

            return definition.SearchRoute && LooksLikeSameIasSlot(text, definition);
        }

        private static bool LooksLikeSameIasSlot(string text, StringPatchDefinition definition)
        {
            if (string.IsNullOrWhiteSpace(text) || !text.Contains(definition.Route, StringComparison.Ordinal))
                return false;

            if (!string.IsNullOrEmpty(definition.Suffix) && !text.Contains(definition.Suffix, StringComparison.Ordinal))
                return false;

            if (definition.IncludeScheme)
                return text.StartsWith("http://", StringComparison.Ordinal) || text.StartsWith("https://", StringComparison.Ordinal);

            return !text.StartsWith("http://", StringComparison.Ordinal)
                && !text.StartsWith("https://", StringComparison.Ordinal)
                && text.Contains(':', StringComparison.Ordinal);
        }

        private static List<long> FindRouteBasedOffsets(byte[] data, StringPatchDefinition definition)
        {
            var offsets = new SortedSet<long>();
            var markers = new[] { $"{definition.Route}{definition.Suffix}", definition.Route }
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct()
                .Select(Ascii.GetBytes);

            foreach (var marker in markers)
            {
                foreach (var markerOffset in FindAll(data, marker))
                {
                    var start = FindStringStart(data, markerOffset);
                    if (start + definition.SlotLength <= data.LongLength)
                        offsets.Add(start);
                }
            }

            return offsets.ToList();
        }

        private static long FindStringStart(byte[] data, long offset)
        {
            var start = offset;
            while (start > 0 && IsUrlCharacter(data[start - 1]))
                start--;

            return start;
        }

        private static NativeIasPatchEntry FindExistingPatch(ModulePatchState state, string namePrefix, long offset)
        {
            return state?.Patches.FirstOrDefault(x =>
                x.Offset == offset &&
                x.Name.StartsWith(namePrefix, StringComparison.Ordinal));
        }

        private static List<long> FindAll(byte[] data, byte[] pattern)
        {
            var matches = new List<long>();
            var offset = 0;

            while (offset <= data.Length - pattern.Length)
            {
                var index = data.AsSpan(offset).IndexOf(pattern);
                if (index < 0)
                    break;

                matches.Add(offset + index);
                offset += index + 1;
            }

            return matches;
        }

        private static byte[] Slice(byte[] data, long offset, int length)
        {
            var buffer = new byte[length];
            Array.Copy(data, offset, buffer, 0, length);
            return buffer;
        }

        private static string ReadAsciiSlot(byte[] bytes)
        {
            var length = Array.IndexOf(bytes, (byte)0);
            if (length < 0)
                length = bytes.Length;

            return Ascii.GetString(bytes, 0, length);
        }

        private static bool IsLikelyStringStart(byte[] data, long offset)
        {
            if (offset <= 0)
                return true;

            var previous = data[offset - 1];
            return previous == 0 || previous < 0x21 || previous > 0x7E || !IsUrlCharacter(previous);
        }

        private static bool IsUrlCharacter(byte value)
        {
            return value is >= (byte)'a' and <= (byte)'z'
                or >= (byte)'A' and <= (byte)'Z'
                or >= (byte)'0' and <= (byte)'9'
                or (byte)'.'
                or (byte)'/'
                or (byte)':'
                or (byte)'-'
                or (byte)'_';
        }

        private static bool IsEnabled(ModulePatchDefinition module)
        {
            var globalValue = Environment.GetEnvironmentVariable("SHITTIM_AUTO_PATCH_NATIVE_IAS");
            if (bool.TryParse(globalValue, out var globalEnabled) && !globalEnabled)
                return false;

            var value = Environment.GetEnvironmentVariable(module.ToggleEnvironmentVariable);
            return bool.TryParse(value, out var enabled)
                ? enabled
                : module.IsEnabled();
        }

        private static string GetModulePath(ModulePatchDefinition module)
        {
            var configuredPath = Environment.GetEnvironmentVariable(module.PathEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(configuredPath))
                configuredPath = module.GetConfiguredPath();

            if (!string.IsNullOrWhiteSpace(configuredPath))
                return ResolvePath(configuredPath);

            return module.GetDefaultPaths().FirstOrDefault(File.Exists);
        }

        private static string ResolvePath(string path)
        {
            if (Path.IsPathRooted(path))
                return path;

            var basePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, path);
            return File.Exists(basePath) ? basePath : Path.GetFullPath(path);
        }

        private static IasPatchTarget GetPatchTarget()
        {
            var config = Config.Instance.ServerConfiguration;
            var port = Environment.GetEnvironmentVariable("SHITTIM_IAS_PATCH_PORT");
            if (string.IsNullOrWhiteSpace(port))
                port = config.HostPort;

            return new IasPatchTarget(DefaultPatchHost, string.IsNullOrWhiteSpace(port) ? "5000" : port.Trim());
        }

        private static string GetStatePath(string path)
        {
            return $"{path}.shittim_native_ias_patch.json";
        }

        private static ModulePatchState LoadState(string statePath)
        {
            if (!File.Exists(statePath))
                return null;

            return JsonSerializer.Deserialize<ModulePatchState>(File.ReadAllText(statePath));
        }

        private static void SaveState(string statePath, ModulePatchState state)
        {
            WriteAtomic(statePath, JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions));
        }

        private enum PatchPadding
        {
            Null,
            PathSegment
        }

        private sealed record IasPatchTarget(string Host, string Port);

        private sealed record ModulePatchDefinition(
            string Name,
            string DisplayName,
            string ToggleEnvironmentVariable,
            Func<bool> IsEnabled,
            string PathEnvironmentVariable,
            Func<string> GetConfiguredPath,
            Func<string[]> GetDefaultPaths,
            StringPatchDefinition[] StringPatches);

        private sealed record StringPatchDefinition(
            string Name,
            bool IncludeScheme,
            string Route,
            string Suffix,
            int SlotLength,
            PatchPadding Padding,
            string[] Candidates,
            bool SearchRoute = true,
            bool SearchTargetText = true);

        private sealed record PatchResult(NativeIasPatchEntry Entry, byte[] Current);

        private sealed class ModulePatchState
        {
            public string ModuleName { get; set; } = "";
            public string DisplayName { get; set; } = "";
            public string ModulePath { get; set; } = "";
            public string TargetHost { get; set; } = "";
            public string TargetPort { get; set; } = "";
            public string OriginalSha256 { get; set; } = "";
            public string PatchedSha256 { get; set; } = "";
            public List<NativeIasPatchEntry> Patches { get; set; } = [];
        }

        private sealed class NativeIasPatchEntry
        {
            public string Name { get; set; } = "";
            public long Offset { get; set; }
            public string Original { get; set; } = "";
            public string Patched { get; set; } = "";
            public string Before { get; set; } = "";
            public string After { get; set; } = "";
        }
    }
}
