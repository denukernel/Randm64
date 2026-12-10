using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Sm64DecompLevelViewer.Services.Build;

internal static class LuaModBuild
{
    private const string StartMarker = "# BEGIN Randm64 compiled Lua target";
    private const string EndMarker = "# END Randm64 compiled Lua target";
    private static readonly string RamRule = """
        # BEGIN Randm64 compiled Lua target
        ifeq ($(MAKECMDGOALS),randm64-lua-build)
        ifeq ($(strip $(ELF)),)
        $(error This repository does not define an N64 ELF target)
        endif
        ifneq ($(filter $(BUILD_DIR)/%.elf,$(ELF)),$(ELF))
        $(error Lua builds require the ELF target to be inside BUILD_DIR)
        endif
        .PHONY: randm64-lua-build
        randm64-lua-build: $(ELF)
        @python3 "$${RANDM64_LUA_STAGER:?Set RANDM64_LUA_STAGER}" --elf "$(ELF)" --sequences "$(or $(SOUND_BIN_DIR),$(BUILD_DIR)/sound)/sequences.bin" --reference "baserom.$(VERSION).z64" --output "build/lua"
        endif
        # END Randm64 compiled Lua target
        """.Replace("@python3", "\t@python3", StringComparison.Ordinal);
    private static readonly string MixinRule = """
        # BEGIN Randm64 ROM mixin target
        ifeq ($(MAKECMDGOALS),randm64-rom-mixin)
        ifeq ($(strip $(ROM)),)
        $(error This repository does not define an N64 ROM target)
        endif
        ifneq ($(filter $(BUILD_DIR)/%.z64,$(ROM)),$(ROM))
        $(error ROM mixin builds require a .z64 ROM target inside BUILD_DIR)
        endif
        .PHONY: randm64-rom-mixin
        randm64-rom-mixin: $(ROM)
        @python3 "$${RANDM64_LUA_STAGER:?Set RANDM64_LUA_STAGER}" --rom "$(ROM)" --reference "baserom.$(VERSION).z64" --output "build/lua"
        endif
        # END Randm64 ROM mixin target
        """.Replace("@python3", "\t@python3", StringComparison.Ordinal);
    public const string OutputPrefix = "Randm64 Lua folder: ";
    public const string PackageDirectory = "build/lua";

    public static bool IsSupported(RepositoryBuildProfile profile) =>
        profile.SupportsN64 && profile.Versions.Contains("us") && profile.Has("ELF") && profile.Has("BUILD_DIR");

    public static void Validate(RepositoryBuildProfile profile, AppSettings settings)
    {
        if (settings.BuildTargetPlatform != "N64" || settings.BuildVersion != "us")
            throw new InvalidOperationException("Lua folder builds require the SM64 US N64 configuration.");
        if (!IsSupported(profile))
            throw new InvalidOperationException("The selected Makefile must define an N64 ELF and BUILD_DIR for Lua builds.");
    }

    public static string BuildDirectory(RepositoryBuildProfile profile, AppSettings settings)
    {
        string signature = BuildConfigurationState.Signature(profile, settings);
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature)))[..12].ToLowerInvariant();
        const string parent = "build/randm64-lua-cache";
        string directory = parent + "/" + settings.BuildVersion + "-" + key;
        foreach (string relative in new[] { "build", parent, directory, PackageDirectory })
        {
            string path = Path.Combine(profile.Root, relative);
            if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The Lua build path contains a symbolic link or junction.");
        }
        return directory;
    }

    public static string MakeArguments(RepositoryBuildProfile profile, AppSettings settings, string directory)
    {
        string root = profile.Root;
        string tools = Path.Combine(AppContext.BaseDirectory, "Tools", "LuaMod");
        string stager = Path.Combine(tools, "stage.py");
        if (!File.Exists(stager)) throw new FileNotFoundException("The Lua mod stager is missing from the application installation.", stager);
        string mixinPacker = Path.Combine(tools, "rom_mixin.py");
        if (!File.Exists(mixinPacker))
            throw new FileNotFoundException("The ROM mixin packer is missing from the Randm64 installation.", mixinPacker);
        string m64Runtime = Path.Combine(tools, "m64_runtime.lua");
        if (!settings.BuildLuaRomMixin && !File.Exists(m64Runtime))
            throw new FileNotFoundException("The Lua M64 loader is missing from this Randm64 installation.", m64Runtime);
        var repository = BuildProcessFactory.WslLocation(root);
        var location = BuildProcessFactory.WslLocation(stager);
        if (location.Path.StartsWith('\\') || location.Distribution != null
            && !location.Distribution.Equals(repository.Distribution, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The Lua packaging tool must be on a local drive or in the repository WSL distribution.");
        return "RANDM64_LUA_STAGER=" + BuildCommandFactory.Quote(location.Path) + " "
            + BuildCommandFactory.CreateMakeArguments(profile, settings)
            + (profile.Has("COMPARE") ? " COMPARE=0" : "")
            + " BUILD_DIR=" + BuildCommandFactory.Quote(directory)
            + (settings.BuildLuaRomMixin ? " randm64-rom-mixin" : " randm64-lua-build");
    }

    public static string FindOutput(string root, string? output, bool romMixin)
    {
        if (output == null) throw new IOException("The Lua build did not report an output folder.");
        string outputRoot = Path.GetFullPath(Path.Combine(root, PackageDirectory));
        string folder = Path.GetFullPath(Path.Combine(root, output));
        if (!string.Equals(folder, outputRoot, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The Lua build reported an unexpected output folder.");
        if (romMixin)
        {
            if (!File.Exists(Path.Combine(folder, "mixin.lua")))
                throw new IOException("The Lua build output is missing its generated ROM mixin.");
        }
        else if (!File.Exists(Path.Combine(folder, "entry.lua"))
            || !File.Exists(Path.Combine(folder, "actor.lua"))
            || !File.Exists(Path.Combine(folder, "randm64_build", "sections.lua"))
            || !File.Exists(Path.Combine(folder, "randm64_build", "runtime.lua"))
            || !File.Exists(Path.Combine(folder, "randm64_build", "m64_runtime.lua")))
            throw new IOException("The Lua build output is missing its entry, linked sections, or M64 loader. Check the Randm64 installation.");
        return folder;
    }

    internal static void InstallRule(string root)
    {
        string path = Path.Combine(root, "Makefile");
        byte[] original = File.ReadAllBytes(path);
        string source = Encoding.UTF8.GetString(original).Replace("\r\n", "\n");
        string ramRule = RamRule.Replace("\r\n", "\n");
        string rule = ramRule + "\n\n" + MixinRule.Replace("\r\n", "\n");
        if (source.Contains(rule, StringComparison.Ordinal)) return;
        string newline = original.AsSpan().IndexOf("\r\n"u8) >= 0 ? "\r\n" : "\n";
        const string musicOptions = " --sequences \"$(or $(SOUND_BIN_DIR),$(BUILD_DIR)/sound)/sequences.bin\" --reference \"baserom.$(VERSION).z64\"";
        const string oldInputs = " \"$${RANDM64_LUA_FOLDER:?Set RANDM64_LUA_FOLDER}\" \"$${RANDM64_LUA_ENTRY:?Set RANDM64_LUA_ENTRY}\"";
        string nestedRule = ramRule.Replace("--output \"build/lua\"", "--output \"$(BUILD_DIR)/mods\"", StringComparison.Ordinal);
        string previousRule = nestedRule.Replace(musicOptions, "", StringComparison.Ordinal)
            .Replace(" --elf ", oldInputs + " --elf ", StringComparison.Ordinal);
        byte[] previousBytes = [];
        int previousOffset = -1;
        foreach (string candidate in new[] { ramRule, nestedRule, previousRule })
        {
            previousBytes = Encoding.UTF8.GetBytes(candidate.Replace("\n", newline));
            previousOffset = original.AsSpan().IndexOf(previousBytes);
            if (previousOffset >= 0) break;
        }
        if (source.Contains("# BEGIN Randm64 ROM mixin target", StringComparison.Ordinal)
            || source.Contains("# END Randm64 ROM mixin target", StringComparison.Ordinal)
            || source.Contains("randm64-rom-mixin:", StringComparison.Ordinal)
            || previousOffset < 0 && (source.Contains(StartMarker, StringComparison.Ordinal)
            || source.Contains(EndMarker, StringComparison.Ordinal) || source.Contains("randm64-lua-build:", StringComparison.Ordinal)))
            throw new InvalidOperationException("The Makefile already contains a different Randm64 Lua target.");

        string temporary = path + ".randm64-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var output = File.Open(temporary, FileMode.CreateNew))
            {
                if (previousOffset >= 0)
                {
                    output.Write(original.AsSpan(0, previousOffset));
                    output.Write(Encoding.UTF8.GetBytes(rule.Replace("\n", newline)));
                    output.Write(original.AsSpan(previousOffset + previousBytes.Length));
                }
                else
                {
                    output.Write(original);
                    output.Write(Encoding.UTF8.GetBytes(("\n\n" + rule + "\n").Replace("\n", newline)));
                }
            }
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(original))
                throw new IOException("The Makefile changed while adding the Lua target. Try again.");
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
