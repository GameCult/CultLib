using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using GameCult.Einherjar;
using GameCult.Einherjar.Policy;
using GameCult.Valhalla.Host;
using GameCult.Valhalla.Host.Einherjar;
using NUnit.Framework;

namespace GameCult.Valhalla.Tests
{
    public interface ITestAuditBrain
    {
        int Evaluate(int input);
    }

    public sealed class MockPilotView
    {
        public int Picture() => 7;
        public bool Sees(int id) => id > 0;
        public void Designate(int id) { }
        public void SelectItem(int slot) { }
    }

    [TestFixture]
    public sealed class ValhallaSubmissionAuditorTests
    {
        private string _tempRoot = null!;
        private string _thisAsmPath = null!;
        private ValhallaAuditPolicy _testHostPolicy = null!;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "valhalla_host_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
            _thisAsmPath = typeof(ITestAuditBrain).Assembly.Location;

            _testHostPolicy = new ValhallaAuditPolicy(
                extraAllowedExactTypes: new[]
                {
                    typeof(ITestAuditBrain).FullName!
                },
                hostAssemblyBindings: new Dictionary<string, Assembly>(StringComparer.Ordinal)
                {
                    [typeof(ITestAuditBrain).Assembly.GetName().Name!] = typeof(ITestAuditBrain).Assembly
                });
        }

        [OneTimeTearDown]
        public void OneTimeTearDown()
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                {
                    Directory.Delete(_tempRoot, recursive: true);
                }
            }
            catch
            {
            }
        }

        [Test]
        public void HostAssembly_HasZeroReferenceToEinherjar()
        {
            Assembly hostAsm = typeof(ValhallaSubmissionAuditor).Assembly;
            AssemblyName[] refs = hostAsm.GetReferencedAssemblies();
            refs.Select(r => r.Name).Should().NotContain(n =>
                string.Equals(n, "GameCult.Einherjar", StringComparison.OrdinalIgnoreCase));

            using var stream = File.OpenRead(hostAsm.Location);
            using var pe = new PEReader(stream);
            MetadataReader md = pe.GetMetadataReader();
            var asmRefNames = md.AssemblyReferences
                .Select(h => md.GetString(md.GetAssemblyReference(h).Name))
                .ToList();
            asmRefNames.Should().NotContain(n =>
                string.Equals(n, "GameCult.Einherjar", StringComparison.OrdinalIgnoreCase));
        }

        [Test]
        public void ValidClosedWorldBot_LoadsRunsAndUnloadsCleanly()
        {
            string source = @"
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using GameCult.Valhalla.Tests;

namespace BotSubmission
{
    public sealed class ValidClosedWorldBot : ITestAuditBrain
    {
        private readonly Dictionary<int, int> _weights = new Dictionary<int, int> { [1] = 3, [2] = 5 };

        public int Evaluate(int input)
        {
            ReadOnlySpan<int> literal = new int[] { 1, 2, 3, 4 };
            Span<int> scratch = new int[4];
            scratch[0] = literal[0] + literal[3];
            ReadOnlySpan<int> ro = scratch;
            int roVal = ro[0];

            var vec = new Vector3(input, 2f, 3f);
            int linqSum = _weights.Values.Where(new Func<int, bool>(IsOdd)).Sum();

            int inAdded = AddIn(in input);
            string formatted = string.Format(CultureInfo.InvariantCulture, ""{0}"", inAdded);
            var handler = new System.Runtime.CompilerServices.DefaultInterpolatedStringHandler(2, 1, CultureInfo.InvariantCulture);
            handler.AppendLiteral(""v="");
            handler.AppendFormatted(inAdded);
            string interp = handler.ToStringAndClear();
            int cmp = string.Compare(formatted, interp, StringComparison.Ordinal);
            bool eq = string.Equals(formatted, ""11"", StringComparison.Ordinal);
            bool starts = interp.StartsWith(""v="", StringComparison.Ordinal);
            bool seqEq = MemoryExtensions.SequenceEqual(""ab"".AsSpan(), ""ab"".AsSpan());
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            var utf8 = System.Text.Encoding.UTF8;
            return roVal + (int)vec.X + linqSum + formatted.Length + interp.Length + (eq ? 1 : 0) + (starts ? 1 : 0) + (seqEq ? 1 : 0) + (utf8 != null ? 1 : 0) + (cmp == 0 ? 0 : 1);
        }

        private static bool IsOdd(int v) => (v & 1) != 0;

        private static int AddIn(in int v) => v + 1;
    }
}
";
            string dllPath = CompileCSharpDll("ValidClosedWorldBot", source, _thisAsmPath);
            WeakReference weakRef = LoadExecuteAndUnload(dllPath, _testHostPolicy, out int result, out string sha);

            result.Should().BeGreaterThan(0);
            sha.Should().MatchRegex("^[0-9a-f]{64}$");

            for (int i = 0; i < 10 && weakRef.IsAlive; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }
            weakRef.IsAlive.Should().BeFalse("collectible AssemblyLoadContext must unload cleanly");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference LoadExecuteAndUnload(
            string dllPath,
            ValhallaAuditPolicy policy,
            out int result,
            out string sha)
        {
            using IsolatedSubmissionHandle<ITestAuditBrain> handle =
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(dllPath, policy);
            sha = handle.SourceSha256;
            ITestAuditBrain instance = handle.CreateInstance();
            result = instance.Evaluate(10);
            WeakReference weakRef = handle.WeakReference;
            handle.Unload();
            return weakRef;
        }

        [Test]
        public void LazyFactory_StructBrain_ZeroMatches_MultiMatches_AndOpenGeneric_AreHandled()
        {
            string structSource = @"
using GameCult.Valhalla.Tests;
namespace BotStruct
{
    public struct StructBot : ITestAuditBrain
    {
        private readonly int _bias;
        public int Evaluate(int input) => input * 3 + _bias;
    }
}";
            string structDll = CompileCSharpDll("StructBotAsm", structSource, _thisAsmPath);
            using (IsolatedSubmissionHandle<ITestAuditBrain> h =
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(structDll, _testHostPolicy))
            {
                ITestAuditBrain b = h.CreateInstance();
                b.Evaluate(7).Should().Be(21);
            }

            // Lazy instanceFactory
            bool factoryCalled = false;
            using (IsolatedSubmissionHandle<ITestAuditBrain> h =
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(
                    structDll,
                    _testHostPolicy,
                    instanceFactory: t =>
                    {
                        factoryCalled = true;
                        return (ITestAuditBrain)Activator.CreateInstance(t)!;
                    }))
            {
                factoryCalled.Should().BeFalse();
                h.CreateInstance().Evaluate(4).Should().Be(12);
                factoryCalled.Should().BeTrue();
            }

            // 0 matches
            string zeroDll = CompileCSharpDll("ZeroBotAsm", "public sealed class NotABrain { }", _thisAsmPath);
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(zeroDll, _testHostPolicy));

            // >1 matches
            string multiSource = @"
using GameCult.Valhalla.Tests;
public sealed class BotA : ITestAuditBrain { public int Evaluate(int x) => x; }
public sealed class BotB : ITestAuditBrain { public int Evaluate(int x) => x + 1; }
";
            string multiDll = CompileCSharpDll("MultiBotAsm", multiSource, _thisAsmPath);
            var multiEx = Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(multiDll, _testHostPolicy));
            multiEx!.Message.Should().Contain("BotA").And.Contain("BotB");

            // Open generic implementation
            string openGenSource = @"
using GameCult.Valhalla.Tests;
public sealed class GenericBot<T> : ITestAuditBrain { public int Evaluate(int x) => x; }
";
            string openGenDll = CompileCSharpDll("OpenGenBotAsm", openGenSource, _thisAsmPath);
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(openGenDll, _testHostPolicy));

            // Open generic / invalid path arg checks
            Assert.Throws<ArgumentException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>("", _testHostPolicy));
            var mi = typeof(ValhallaSubmissionAuditor).GetMethod(nameof(ValhallaSubmissionAuditor.LoadIsolatedBrain))!.MakeGenericMethod(typeof(List<>));
            Assert.Throws<InvalidOperationException>(() => mi.Invoke(null, new object?[] { structDll, _testHostPolicy, null }));
        }

        [Test]
        public void SiblingBundle_CompositeSha256_ZeroToctou_AndSiblingExploits()
        {
            string bundleDir = CreateSubDir("bundle_ok");
            string siblingSrc = @"
namespace BotSibling
{
    public static class MathHelper
    {
        public static int Double(int x) => x * 2;
    }
}";
            string siblingDll = CompileCSharpDll("BotSiblingHelper", siblingSrc, Array.Empty<string>(), outputDir: bundleDir);

            string mainSrc = @"
using GameCult.Valhalla.Tests;
using BotSibling;
namespace BotMain
{
    public sealed class BundleBot : ITestAuditBrain
    {
        public int Evaluate(int input) => MathHelper.Double(input) + 1;
    }
}";
            string mainDll = CompileCSharpDll("BotBundleMain", mainSrc, new[] { _thisAsmPath, siblingDll }, outputDir: bundleDir);

            byte[] mainBytes = File.ReadAllBytes(mainDll);
            byte[] sibBytes = File.ReadAllBytes(siblingDll);
            string mainSha = Sha256Hex(mainBytes);
            string sibSha = Sha256Hex(sibBytes);
            string expectedComposite = Sha256Hex(Encoding.UTF8.GetBytes(
                "valhalla.bundle.v1\0" +
                $"13:BotBundleMain:{mainBytes.Length}:{mainSha}\n" +
                $"16:BotSiblingHelper:{sibBytes.Length}:{sibSha}\n"));

            using IsolatedSubmissionHandle<ITestAuditBrain> handle =
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(mainDll, _testHostPolicy);
            handle.SourceSha256.Should().Be(expectedComposite);
            handle.AssemblyDigests.Should().HaveCount(2);

            // Renamed sibling DLL (AssemblyDefinition.Name mismatch) - compile before deleting siblingDll
            string renamedDir = CreateSubDir("bundle_renamed");
            string evilSib = CompileCSharpDll("EvilWrongName", siblingSrc, Array.Empty<string>(), outputDir: renamedDir);
            string renamedMain = CompileCSharpDll("MainRefSib", mainSrc, new[] { _thisAsmPath, siblingDll }, outputDir: renamedDir);
            string fakeSibPath = Path.Combine(renamedDir, "BotSiblingHelper.dll");
            File.Copy(evilSib, fakeSibPath, overwrite: true);
            File.Delete(evilSib);
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(renamedMain, _testHostPolicy));

            // Zero-TOCTOU: delete sibling from disk before activating & executing
            File.Delete(siblingDll);
            ITestAuditBrain brain = handle.CreateInstance();
            brain.Evaluate(5).Should().Be(11);

            // Sibling defining System.IO.File TypeDef
            string evilSysDir = CreateSubDir("bundle_sys_sib");
            string evilSysSibSrc = @"
namespace System.IO
{
    public static class File
    {
        public static int Read() => 42;
    }
}";
            CompileCSharpDll("SysHelperSib", evilSysSibSrc, Array.Empty<string>(), outputDir: evilSysDir);
            string callerSysMain = EmitCustomPe("CallerSysMain", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                AssemblyReferenceHandle sibRef = mb.AddAssemblyReference(mb.GetOrAddString("SysHelperSib"), new Version(1, 0, 0, 0), default, default, default, default);
                mb.AddTypeReference(sibRef, mb.GetOrAddString("System.IO"), mb.GetOrAddString("File"));
                _ = sysRt;
            }, outputDir: evilSysDir);
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(callerSysMain, _testHostPolicy));
        }

        [Test]
        public void PeTables_CorFlags_ClassLayout_And_RoslynAttributeShapes_AreEnforced()
        {
            // 1. Empty / malformed PE / non-assembly module
            string emptyPath = WriteBytes("empty.dll", Array.Empty<byte>());
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(emptyPath, _testHostPolicy));

            string garbagePath = WriteBytes("garbage.dll", new byte[] { 0x4D, 0x5A, 0x00, 0x01, 0x02 });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(garbagePath, _testHostPolicy));

            // 2. Main-DLL name collision with AllowedAssemblyReferences
            string collideMain = EmitCustomPe("System.Runtime", (mb, il) => EmitMinimalValidBody(mb, il));
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(collideMain, _testHostPolicy));

            // 3. Duplicate-casing AssemblyReference
            string dupCaseRef = EmitCustomPe("DupCaseBot", (mb, il) =>
            {
                mb.AddAssemblyReference(mb.GetOrAddString("MySib"), new Version(1, 0, 0, 0), default, default, default, default);
                mb.AddAssemblyReference(mb.GetOrAddString("mysib"), new Version(1, 0, 0, 0), default, default, default, default);
                EmitMinimalValidBody(mb, il);
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(dupCaseRef, _testHostPolicy));

            // 4. ExportedType forwarder shim
            string fwdShim = EmitCustomPe("FwdShimBot", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                mb.AddExportedType(
                    TypeAttributes.Public,
                    mb.GetOrAddString("System.IO"),
                    mb.GetOrAddString("File"),
                    sysRt,
                    0);
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(fwdShim, _testHostPolicy));

            // 5. ModuleRef, ImplMap, FieldLayout, File tables, <Module>.cctor, IsAssembly==false
            string modRefDll = EmitCustomPe("ModRefBot", (mb, il) =>
            {
                EmitMinimalValidBody(mb, il);
                mb.AddModuleReference(mb.GetOrAddString("kernel32.dll"));
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(modRefDll, _testHostPolicy));

            string implMapDll = EmitCustomPe("ImplMapBot", (mb, il) =>
            {
                EmitMinimalValidBody(mb, il, out MethodDefinitionHandle mHandle);
                var mr = mb.AddModuleReference(mb.GetOrAddString("kernel32.dll"));
                mb.AddMethodImport(mHandle, MethodImportAttributes.CallingConventionWinApi, mb.GetOrAddString("Sleep"), mr);
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(implMapDll, _testHostPolicy));

            string netModuleDll = EmitCustomPe("NetModuleOnly", (mb, il) =>
            {
                EmitMinimalValidBody(mb, il);
            }, includeAssemblyRow: false);
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(netModuleDll, _testHostPolicy));

            string moduleCctorDll = EmitCustomPe("ModuleCctorBot", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = mb.AddAssemblyReference(
                    mb.GetOrAddString("System.Runtime"), new Version(8, 0, 0, 0), default, default, default, default);
                mb.AddTypeDefinition(default, default, mb.GetOrAddString("<Module>"), default,
                    MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
                var sig = new BlobBuilder();
                new BlobEncoder(sig).MethodSignature(isInstanceMethod: false).Parameters(0, r => r.Void(), p => { });
                int rva = WriteTinyMethodBody(il, new byte[] { 0x2A });
                mb.AddMethodDefinition(
                    MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                    MethodImplAttributes.IL | MethodImplAttributes.Managed,
                    mb.GetOrAddString(".cctor"),
                    mb.GetOrAddBlob(sig),
                    rva,
                    MetadataTokens.ParameterHandle(1));
                _ = sysRt;
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(moduleCctorDll, _testHostPolicy));

            // 6. CorFlags (clear ILOnly, set NativeEntryPoint) & VTableFixups / ManagedNativeHeaderDirectory
            string validMinimal = EmitCustomPe("ValidMinimalBase", (mb, il) => EmitMinimalValidBody(mb, il));
            byte[] baseBytes = File.ReadAllBytes(validMinimal);

            byte[] noIlOnly = PatchCorFlags(baseBytes, clearFlags: CorFlags.ILOnly, setFlags: 0);
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(WriteBytes("noIlOnly.dll", noIlOnly), _testHostPolicy));

            byte[] nativeEntry = PatchCorFlags(baseBytes, clearFlags: 0, setFlags: CorFlags.NativeEntryPoint);
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(WriteBytes("nativeEntry.dll", nativeEntry), _testHostPolicy));

            byte[] vtableFixup = PatchCorDirectory(baseBytes, corRelativeOffset: 48, rva: 0x2000, size: 8);
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(WriteBytes("vtableFixup.dll", vtableFixup), _testHostPolicy));

            byte[] managedNative = PatchCorDirectory(baseBytes, corRelativeOffset: 64, rva: 0x2000, size: 8);
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(WriteBytes("managedNative.dll", managedNative), _testHostPolicy));

            // 7. ClassLayout bomb
            string classLayoutBomb = EmitCustomPe("ClassLayoutBomb", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle valTypeRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("ValueType"));
                TypeDefinitionHandle bombTd = mb.AddTypeDefinition(
                    TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.ExplicitLayout,
                    mb.GetOrAddString("Bomb"),
                    mb.GetOrAddString("BigStruct"),
                    valTypeRef,
                    MetadataTokens.FieldDefinitionHandle(1),
                    MetadataTokens.MethodDefinitionHandle(1));
                mb.AddTypeLayout(bombTd, 1, 100000);
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(classLayoutBomb, _testHostPolicy));

            // 8. Top-level & nested System/Microsoft TypeDefs + spoofed NullableAttribute vs valid 1-ctor & 2-ctor NullableAttribute
            string topSysDll = EmitCustomPe("TopSysBot", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle objRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("Object"));
                mb.AddTypeDefinition(
                    TypeAttributes.Public,
                    mb.GetOrAddString("System"),
                    mb.GetOrAddString("FakeType"),
                    objRef,
                    MetadataTokens.FieldDefinitionHandle(1),
                    MetadataTokens.MethodDefinitionHandle(1));
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(topSysDll, _testHostPolicy));

            string nestedSysDll = EmitCustomPe("NestedSysBot", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle objRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("Object"));
                TypeDefinitionHandle outerSys = mb.AddTypeDefinition(
                    TypeAttributes.Public | TypeAttributes.Sealed,
                    mb.GetOrAddString("System.Evil"),
                    mb.GetOrAddString("Outer"),
                    objRef,
                    MetadataTokens.FieldDefinitionHandle(1),
                    MetadataTokens.MethodDefinitionHandle(1));
                TypeDefinitionHandle nestedTd = mb.AddTypeDefinition(
                    TypeAttributes.NestedPublic | TypeAttributes.Sealed,
                    default,
                    mb.GetOrAddString("SneakyNested"),
                    objRef,
                    MetadataTokens.FieldDefinitionHandle(1),
                    MetadataTokens.MethodDefinitionHandle(1));
                mb.AddNestedType(nestedTd, outerSys);
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(nestedSysDll, _testHostPolicy));

            // Spoofed NullableAttribute shape (wrong field type Int32 instead of Byte[])
            string spoofedNullableDll = EmitCustomPe("SpoofedNullableBot", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle attrRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("Attribute"));
                var fieldSig = new BlobBuilder();
                new BlobEncoder(fieldSig).FieldSignature().Int32();
                FieldDefinitionHandle fHandle = mb.AddFieldDefinition(
                    FieldAttributes.Public | FieldAttributes.InitOnly,
                    mb.GetOrAddString("NullableFlags"),
                    mb.GetOrAddBlob(fieldSig));
                var ctorSig = new BlobBuilder();
                new BlobEncoder(ctorSig).MethodSignature(isInstanceMethod: true).Parameters(1, r => r.Void(), p => p.AddParameter().Type().Byte());
                int rva = WriteTinyMethodBody(il, new byte[] { 0x2A });
                MethodDefinitionHandle cHandle = mb.AddMethodDefinition(
                    MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                    MethodImplAttributes.IL | MethodImplAttributes.Managed,
                    mb.GetOrAddString(".ctor"),
                    mb.GetOrAddBlob(ctorSig),
                    rva,
                    MetadataTokens.ParameterHandle(1));
                mb.AddTypeDefinition(
                    TypeAttributes.NotPublic | TypeAttributes.Sealed,
                    mb.GetOrAddString("System.Runtime.CompilerServices"),
                    mb.GetOrAddString("NullableAttribute"),
                    attrRef,
                    fHandle,
                    cHandle);
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(spoofedNullableDll, _testHostPolicy));

            // Valid 2-ctor NullableAttribute (matches Roslyn emitted when both byte and byte[] forms used)
            string twoCtorNullableSrc = @"
#nullable enable
using GameCult.Valhalla.Tests;
public sealed class TwoCtorNullableBot : ITestAuditBrain
{
    public string? Name { get; set; }
    public DictionaryBox<string, string?>? Pair { get; set; }
    public int Evaluate(int x) => x + (Name?.Length ?? 0) + (Pair != null ? 1 : 0);
}
public sealed class DictionaryBox<T1, T2> { }
";
            string twoCtorDll = CompileCSharpDll("TwoCtorNullableBot", twoCtorNullableSrc, _thisAsmPath);
            using (IsolatedSubmissionHandle<ITestAuditBrain> h =
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(twoCtorDll, _testHostPolicy))
            {
                h.CreateInstance().Evaluate(5).Should().Be(5);
            }
        }

        [Test]
        public void MemberOverloadGates_ForbiddenTypes_And_PolicyWideningGuards_AreEnforced()
        {
            // Non-widening namespace guards
            string[] badNamespaces =
            {
                "", "   ", "System", "Microsoft", "Microsoft.Win32",
                "System.Reflection", "System.Reflection.Emit",
                "System.Threading", "System.Threading.Tasks",
                "System.IO", "System.IO.Pipes",
                "System.Net", "System.Net.Http",
                "System.Runtime", "System.Runtime.InteropServices", "System.Runtime.CompilerServices", "System.Runtime.Loader",
                "System.Diagnostics", "System.Diagnostics.Process",
                "System.Security", "System.Security.Cryptography",
                "System.Globalization", "System.Buffers",
                "System.Linq.Expressions", "System.Linq.Parallel",
                "System.Collections.Concurrent",
                "System.Text.Json", "System.Text.RegularExpressions"
            };
            foreach (string ns in badNamespaces)
            {
                Assert.Throws<ArgumentException>(() => new ValhallaAuditPolicy(extraAllowedNamespaces: new[] { ns }), ns);
            }

            // Non-widening type & member guards
            Assert.Throws<ArgumentException>(() => new ValhallaAuditPolicy(extraAllowedExactTypes: new[] { "Microsoft.Win32.Registry" }));
            Assert.Throws<ArgumentException>(() => new ValhallaAuditPolicy(extraAllowedExactTypes: new[] { "System.Runtime.InteropServices.Marshal" }));
            Assert.Throws<ArgumentException>(() => new ValhallaAuditPolicy(extraAllowedExactTypes: new[] { "System.String" }));
            Assert.Throws<ArgumentException>(() => new ValhallaAuditPolicy(extraAllowedTypeMembers: new Dictionary<string, IReadOnlyCollection<string>>
            {
                ["System.Action"] = new[] { "DynamicInvoke" }
            }));
            Assert.Throws<ArgumentException>(() => new ValhallaAuditPolicy(extraAllowedTypeMembers: new Dictionary<string, IReadOnlyCollection<string>>
            {
                ["System.MemoryExtensions"] = new[] { "ToLower" }
            }));

            // Precedence: Forbidden > NamespaceAllowed
            string precBot = EmitCustomPe("PrecBot", (mb, il) =>
            {
                AssemblyReferenceHandle hostRef = mb.AddAssemblyReference(mb.GetOrAddString("MyHost"), new Version(1, 0, 0, 0), default, default, default, default);
                EmitMinimalValidBody(mb, il);
                mb.AddTypeReference(hostRef, mb.GetOrAddString("MyArena"), mb.GetOrAddString("SecretState"));
            });
            var precPolicyWithHost = new ValhallaAuditPolicy(
                extraAllowedAssemblies: new[] { "MyHost" },
                extraAllowedNamespaces: new[] { "MyArena" },
                extraForbiddenTypes: new[] { "MyArena.SecretState" });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(precBot, precPolicyWithHost));

            // Member/overload C# exploits
            string[] badCSharpBodies =
            {
                "var c = System.Globalization.CultureInfo.CurrentCulture;",
                "System.Text.Encoding.RegisterProvider(null!);",
                "var st = new System.InvalidOperationException(\"x\").StackTrace;",
                "System.Action a = () => { }; var m = a.Method;",
                "System.Action a = () => { }; int h = a.GetHashCode();",
                "var th = typeof(int).TypeHandle.Value;",
                "System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack();",
                "int h = System.StringComparer.Ordinal.GetHashCode(\"x\");",
                "int c = \"a\".CompareTo(\"b\");",
                "string l = \"A\".ToLower();",
                "string f = string.Format(\"{0}\", 1);",
                "int cmp = string.Compare(\"a\", \"b\");",
                "int x = 5; string s = $\"{x}\";",
                "var sp = \"ABC\".AsSpan(); sp.ToLower(new char[3], System.Globalization.CultureInfo.InvariantCulture);",
                "var ht = new System.Collections.Hashtable();",
                "var cc = System.Collections.CaseInsensitiveComparer.Default;",
                "var rc = System.Collections.Generic.ReferenceEqualityComparer.Instance;",
                "var x = new object().GetHashCode();",
                "var y = new object().GetType();"
            };

            for (int i = 0; i < badCSharpBodies.Length; i++)
            {
                // Skip unsafe block since AllowUnsafeBlocks is false; test pointer via MetadataBuilder below
                if (badCSharpBodies[i].Contains("unsafe")) continue;
                string code = $@"
using System;
using GameCult.Valhalla.Tests;
public sealed class BadMemberBot_{i} : ITestAuditBrain
{{
    public int Evaluate(int input)
    {{
        {badCSharpBodies[i]}
        return input;
    }}
}}";
                string dll = CompileCSharpDll($"BadMember_{i}", code, _thisAsmPath);
                Assert.Throws<ValhallaAuditViolationException>(() =>
                    ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(dll, _testHostPolicy),
                    $"Expected rejection for snippet #{i}: {badCSharpBodies[i]}");
            }

            // IntPtr.ToPointer() MemberRef check
            string intPtrToPtrDll = EmitCustomPe("IntPtrToPointerBot", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle intPtrRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("IntPtr"));
                var sigBlob = new BlobBuilder();
                new BlobEncoder(sigBlob).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Type().VoidPointer(), p => { });
                mb.AddMemberReference(intPtrRef, mb.GetOrAddString("ToPointer"), mb.GetOrAddBlob(sigBlob));
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(intPtrToPtrDll, _testHostPolicy));

            // Custom Exception subclass calling get_StackTrace
            string badExSubclass = CompileCSharpDll("BadExSub", @"
using System;
using GameCult.Valhalla.Tests;
public sealed class MyEx : InvalidOperationException { }
public sealed class ExSubBot : ITestAuditBrain
{
    public int Evaluate(int input)
    {
        var ex = new MyEx();
        return ex.StackTrace?.Length ?? 0;
    }
}", _thisAsmPath);
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(badExSubclass, _testHostPolicy));

            // Consumer 2 MockPilotView exact allowlist + member gate blocks Designate
            var pilotPolicy = new ValhallaAuditPolicy(
                extraAllowedExactTypes: new[] { typeof(MockPilotView).FullName!, typeof(ITestAuditBrain).FullName! },
                extraAllowedTypeMembers: new Dictionary<string, IReadOnlyCollection<string>>
                {
                    [typeof(MockPilotView).FullName!] = new[] { ".ctor", "Picture", "Sees" }
                },
                hostAssemblyBindings: new Dictionary<string, Assembly>
                {
                    [typeof(ITestAuditBrain).Assembly.GetName().Name!] = typeof(ITestAuditBrain).Assembly
                });

            string pilotGoodDll = CompileCSharpDll("PilotGood", @"
using GameCult.Valhalla.Tests;
public sealed class PilotGoodBot : ITestAuditBrain
{
    public int Evaluate(int x)
    {
        var pv = new MockPilotView();
        return pv.Sees(x) ? pv.Picture() : 0;
    }
}", _thisAsmPath);
            using (IsolatedSubmissionHandle<ITestAuditBrain> h =
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(pilotGoodDll, pilotPolicy))
            {
                h.CreateInstance().Evaluate(1).Should().Be(7);
            }

            string pilotBadDll = CompileCSharpDll("PilotBad", @"
using GameCult.Valhalla.Tests;
public sealed class PilotBadBot : ITestAuditBrain
{
    public int Evaluate(int x)
    {
        new MockPilotView().Designate(x);
        return 0;
    }
}", _thisAsmPath);
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(pilotBadDll, pilotPolicy));
        }

        [Test]
        public void IlOpcodes_DagMemoization_Modifiers_Constraints_And_Finalize_AreEnforced()
        {
            // 1. Destructor (~Bot)
            string dtorDll = CompileCSharpDll("DtorBot", @"
using GameCult.Valhalla.Tests;
public sealed class DtorBot : ITestAuditBrain
{
    ~DtorBot() { }
    public int Evaluate(int x) => x;
}", _thisAsmPath);
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(dtorDll, _testHostPolicy));

            // 2. MethodImpl (0x19) overriding Object::Finalize
            string methodImplFinalizeDll = EmitCustomPe("MethodImplFinalize", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il, out MethodDefinitionHandle mHandle);
                TypeReferenceHandle objRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("Object"));
                var sigBlob = new BlobBuilder();
                new BlobEncoder(sigBlob).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Void(), p => { });
                MemberReferenceHandle objFinalizeRef = mb.AddMemberReference(objRef, mb.GetOrAddString("Finalize"), mb.GetOrAddBlob(sigBlob));
                mb.AddMethodImplementation(MetadataTokens.TypeDefinitionHandle(2), mHandle, objFinalizeRef);
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(methodImplFinalizeDll, _testHostPolicy));

            // 3. Explicit IDisposable.Dispose() MethodImpl MUST pass
            string explicitDisposeDll = CompileCSharpDll("ExplicitDispose", @"
using System;
using GameCult.Valhalla.Tests;
public sealed class DisposeBot : ITestAuditBrain, IDisposable
{
    public int Evaluate(int x) => x;
    void IDisposable.Dispose() { }
}", _thisAsmPath);
            using (IsolatedSubmissionHandle<ITestAuditBrain> h =
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(explicitDisposeDll, _testHostPolicy))
            {
                h.CreateInstance().Evaluate(9).Should().Be(9);
            }

            // 4. Non-readonly static field + stsfld outside .cctor
            string mutableStaticDll = CompileCSharpDll("MutableStatic", @"
using GameCult.Valhalla.Tests;
public sealed class MutableStaticBot : ITestAuditBrain
{
    private static int _counter;
    public int Evaluate(int x) => ++_counter + x;
}", _thisAsmPath);
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(mutableStaticDll, _testHostPolicy));

            // 5. ldsflda (0x7F)
            string ldsfldaDll = EmitCustomPe("LdsfldaBot", (mb, il) =>
            {
                EmitMinimalValidBody(mb, il, ilBytes: new byte[] { 0x7F, 0x01, 0x00, 0x00, 0x04, 0x26, 0x2A });
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(ldsfldaDll, _testHostPolicy));

            // 6. Forbidden IL opcodes: 0xFE 0x12, 0xFE 0x13, 0xFE 0x19, 0xFE 0x0F, 0xF8, 0x27, oversized switch, truncated operand
            byte[][] badIlSeqs =
            {
                new byte[] { 0xFE, 0x12, 0x01, 0x2A },
                new byte[] { 0xFE, 0x13, 0x2A },
                new byte[] { 0xFE, 0x19, 0x01, 0x2A },
                new byte[] { 0x16, 0xFE, 0x0F, 0x26, 0x2A },
                new byte[] { 0xF8, 0x2A },
                new byte[] { 0x27, 0x01, 0x00, 0x00, 0x06 },
                new byte[] { 0x45, 0x10, 0x27, 0x00, 0x00 }, // switch count 10000 > MaxSwitchCases
                new byte[] { 0x20, 0x01, 0x02 } // truncated ldc.i4
            };
            for (int i = 0; i < badIlSeqs.Length; i++)
            {
                string badIlDll = EmitCustomPe($"BadIl_{i}", (mb, il) => EmitMinimalValidBody(mb, il, ilBytes: badIlSeqs[i]));
                var ilEx = Assert.Throws<ValhallaAuditViolationException>(() =>
                    ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(badIlDll, _testHostPolicy),
                    $"Bad IL sequence #{i} should be rejected");
                ilEx!.Message.Should().NotContain("No public concrete implementation");
            }

            // 7. MemberRef signature pointer + TypedReference + modreq(Forbidden) + InterfaceImpl + GenericParamConstraint
            string ptrMemberRef = EmitCustomPe("PtrMemberRef", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle mathRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("Math"));
                var sigBlob = new BlobBuilder();
                new BlobEncoder(sigBlob).MethodSignature(isInstanceMethod: false).Parameters(1, r => r.Void(), p => p.AddParameter().Type().Pointer().Int32());
                mb.AddMemberReference(mathRef, mb.GetOrAddString("Abs"), mb.GetOrAddBlob(sigBlob));
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(ptrMemberRef, _testHostPolicy));

            string modreqForbidden = EmitCustomPe("ModreqForbidden", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle envRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("Environment"));
                var tsBlob = new BlobBuilder();
                var enc = new BlobEncoder(tsBlob).TypeSpecificationSignature();
                enc.CustomModifiers().AddModifier(envRef, isOptional: false);
                enc.Int32();
                mb.AddTypeSpecification(mb.GetOrAddBlob(tsBlob));
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(modreqForbidden, _testHostPolicy));

            string typedRefDll = EmitCustomPe("TypedRefBot", (mb, il) =>
            {
                EmitMinimalValidBody(mb, il);
                var tsBlob = new BlobBuilder();
                new BlobEncoder(tsBlob).TypeSpecificationSignature().TypedReference();
                mb.AddTypeSpecification(mb.GetOrAddBlob(tsBlob));
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(typedRefDll, _testHostPolicy));

            string gpConstraintMetadataOnly = EmitCustomPe("GpConstraintMeta", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle inAttr = mb.AddTypeReference(sysRt, mb.GetOrAddString("System.Runtime.InteropServices"), mb.GetOrAddString("InAttribute"));
                GenericParameterHandle gp = mb.AddGenericParameter(MetadataTokens.TypeDefinitionHandle(2), GenericParameterAttributes.None, mb.GetOrAddString("T"), 0);
                mb.AddGenericParameterConstraint(gp, inAttr);
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(gpConstraintMetadataOnly, _testHostPolicy));

            string ifaceMetadataOnly = EmitCustomPe("IfaceMeta", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle inAttr = mb.AddTypeReference(sysRt, mb.GetOrAddString("System.Runtime.InteropServices"), mb.GetOrAddString("InAttribute"));
                mb.AddInterfaceImplementation(MetadataTokens.TypeDefinitionHandle(2), inAttr);
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(ifaceMetadataOnly, _testHostPolicy));

            string staticLambdaDll = CompileCSharpDll("StaticLambdaCache", @"
using System.Linq;
using GameCult.Valhalla.Tests;
public sealed class LambdaBot : ITestAuditBrain
{
    public int Evaluate(int x) => x + new[] { 1, 2, 3 }.Count(v => v > 0);
}", _thisAsmPath);
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(staticLambdaDll, _testHostPolicy));

            // 8. 30-row O(N) TypeRef + TypeSpec DAG (< 100ms)
            string dagDir = CreateSubDir("dag30");
            var dagSb = new StringBuilder("namespace DagHost {\n");
            for (int i = 0; i < 30; i++)
            {
                dagSb.Append($"public class N{i} {{ ");
            }
            for (int i = 0; i < 30; i++)
            {
                dagSb.Append("} ");
            }
            dagSb.Append("\n}");
            CompileCSharpDll("DagHostSib", dagSb.ToString(), Array.Empty<string>(), outputDir: dagDir);
            string dagDll = EmitCustomPe("Dag30Rows", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                AssemblyReferenceHandle sibRef = mb.AddAssemblyReference(mb.GetOrAddString("DagHostSib"), new Version(1, 0, 0, 0), default, default, default, default);
                TypeReferenceHandle cur = mb.AddTypeReference(sibRef, mb.GetOrAddString("DagHost"), mb.GetOrAddString("N0"));
                for (int i = 1; i < 30; i++)
                {
                    cur = mb.AddTypeReference(cur, default, mb.GetOrAddString($"N{i}"));
                }
                TypeReferenceHandle valueTuple2 = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("ValueTuple`2"));
                for (int i = 0; i < 30; i++)
                {
                    var nodeBlob = new BlobBuilder();
                    var nodeEnc = new BlobEncoder(nodeBlob).TypeSpecificationSignature().GenericInstantiation(valueTuple2, 2, isValueType: true);
                    nodeEnc.AddArgument().Type(cur, isValueType: false);
                    nodeEnc.AddArgument().Int32();
                    mb.AddTypeSpecification(mb.GetOrAddBlob(nodeBlob));
                }
            }, outputDir: dagDir);
            var sw = Stopwatch.StartNew();
            // Note: valid minimal PE without ITestAuditBrain throws "No public concrete implementation" AFTER auditing DAG
            var dagEx = Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(dagDll, _testHostPolicy));
            sw.Stop();
            dagEx!.Message.Should().Contain("No public concrete implementation");
            sw.ElapsedMilliseconds.Should().BeLessThan(200);
        }

        [Test]
        public void CutV1cS1_SecurityAndDeterminismRegressions_AreEnforced()
        {
            // 1. Truncated PEs (truncMinus1, truncHalf, and truncated sibling) must fail with ValhallaAuditViolationException, not raw BadImageFormatException
            string validBotDll = CompileCSharpDll("ValidForTrunc", @"
using GameCult.Valhalla.Tests;
public sealed class ValidForTruncBot : ITestAuditBrain
{
    public int Evaluate(int x) => x + 1;
}", _thisAsmPath);
            byte[] validBytes = File.ReadAllBytes(validBotDll);
            string truncMinus1 = WriteBytes("trunc_minus1.dll", validBytes.Take(validBytes.Length - 1).ToArray());
            string truncHalf = WriteBytes("trunc_half.dll", validBytes.Take(validBytes.Length / 2).ToArray());
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(truncMinus1, _testHostPolicy));
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(truncHalf, _testHostPolicy));

            string truncSibDir = CreateSubDir("trunc_sib");
            string sibPath = CompileCSharpDll("TruncSib", "public class TruncHelper { public static int Add(int x) => x + 1; }", Array.Empty<string>(), outputDir: truncSibDir);
            string mainWithTruncSibField = CompileCSharpDll("MainTruncSibField", @"
using GameCult.Valhalla.Tests;
public sealed class MainTruncSibFieldBot : ITestAuditBrain
{
    public TruncHelper? Helper;
    public int Evaluate(int x) => TruncHelper.Add(x);
}", new[] { _thisAsmPath, sibPath }, outputDir: truncSibDir);
            string mainWithTruncSibLazy = CompileCSharpDll("MainTruncSibLazy", @"
using GameCult.Valhalla.Tests;
public sealed class MainTruncSibLazyBot : ITestAuditBrain
{
    public int Evaluate(int x) => TruncHelper.Add(x);
}", new[] { _thisAsmPath, sibPath }, outputDir: truncSibDir);
            byte[] sibBytes = File.ReadAllBytes(sibPath);
            byte[] truncSibBytes = sibBytes.Take(sibBytes.Length - 1).ToArray();
            File.WriteAllBytes(sibPath, truncSibBytes);
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(mainWithTruncSibField, _testHostPolicy));
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(mainWithTruncSibLazy, _testHostPolicy));
            var directAlc = new IsolatedBotLoadContext(
                new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase) { ["TruncSib"] = truncSibBytes },
                _testHostPolicy);
            try
            {
                var alcEx = Assert.Throws<FileLoadException>(() =>
                    directAlc.LoadFromAssemblyName(new AssemblyName("TruncSib")));
                alcEx!.InnerException.Should().BeOfType<ValhallaAuditViolationException>();
            }
            finally
            {
                directAlc.Unload();
            }

            // 2. Cyclic NestedClass table must fail fast with ValhallaAuditViolationException (no hang/OOM)
            string cyclicNestedDll = EmitCustomPe("CyclicNested", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle objRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("Object"));
                TypeDefinitionHandle tdA = mb.AddTypeDefinition(
                    TypeAttributes.NestedPublic,
                    default,
                    mb.GetOrAddString("CycleA"),
                    objRef,
                    MetadataTokens.FieldDefinitionHandle(1),
                    MetadataTokens.MethodDefinitionHandle(2));
                TypeDefinitionHandle tdB = mb.AddTypeDefinition(
                    TypeAttributes.NestedPublic,
                    default,
                    mb.GetOrAddString("CycleB"),
                    objRef,
                    MetadataTokens.FieldDefinitionHandle(1),
                    MetadataTokens.MethodDefinitionHandle(2));
                mb.AddNestedType(tdA, tdB);
                mb.AddNestedType(tdB, tdA);
            });
            var sw = Stopwatch.StartNew();
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(cyclicNestedDll, _testHostPolicy));
            sw.Stop();
            sw.ElapsedMilliseconds.Should().BeLessThan(1000);

            // 3. 34-hop Exception subclass calling get_StackTrace must fail closed
            var deepExSrc = new StringBuilder(@"
using System;
using GameCult.Valhalla.Tests;
public class Ex0 : Exception { }
");
            for (int i = 1; i <= 34; i++)
            {
                deepExSrc.AppendLine($"public class Ex{i} : Ex{i - 1} {{ }}");
            }
            deepExSrc.AppendLine(@"
public sealed class DeepExBot : ITestAuditBrain
{
    public int Evaluate(int x)
    {
        try { throw new Ex34(); }
        catch (Ex34 ex) { return ex.StackTrace?.Length ?? 0; }
    }
}");
            string deepExDll = CompileCSharpDll("Deep34HopEx", deepExSrc.ToString(), _thisAsmPath);
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(deepExDll, _testHostPolicy));

            // 4. Custom Exception subclass calling ToString via MemberRef must be blocked
            string customExToStringDll = EmitCustomPe("CustomExToString", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle exRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("Exception"));
                TypeDefinitionHandle myEx = mb.AddTypeDefinition(
                    TypeAttributes.Public,
                    default,
                    mb.GetOrAddString("MyEx"),
                    exRef,
                    MetadataTokens.FieldDefinitionHandle(1),
                    MetadataTokens.MethodDefinitionHandle(2));
                var sig = new BlobBuilder();
                new BlobEncoder(sig).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Type().String(), p => { });
                mb.AddMemberReference(myEx, mb.GetOrAddString("ToString"), mb.GetOrAddBlob(sig));
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(customExToStringDll, _testHostPolicy));

            // 5. External GetHashCode on StringBuilder, List<int>, ImmutableArray<int> and struct without override must be blocked
            string sbGetHashCodeDll = EmitCustomPe("SbGetHashCode", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle sbRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System.Text"), mb.GetOrAddString("StringBuilder"));
                var sig = new BlobBuilder();
                new BlobEncoder(sig).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Type().Int32(), p => { });
                mb.AddMemberReference(sbRef, mb.GetOrAddString("GetHashCode"), mb.GetOrAddBlob(sig));
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(sbGetHashCodeDll, _testHostPolicy));

            string listGetHashCodeDll = EmitCustomPe("ListGetHashCode", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle listRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System.Collections.Generic"), mb.GetOrAddString("List`1"));
                var tsBlob = new BlobBuilder();
                var tsEnc = new BlobEncoder(tsBlob).TypeSpecificationSignature().GenericInstantiation(listRef, 1, isValueType: false);
                tsEnc.AddArgument().Int32();
                TypeSpecificationHandle listIntSpec = mb.AddTypeSpecification(mb.GetOrAddBlob(tsBlob));
                var sig = new BlobBuilder();
                new BlobEncoder(sig).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Type().Int32(), p => { });
                mb.AddMemberReference(listIntSpec, mb.GetOrAddString("GetHashCode"), mb.GetOrAddBlob(sig));
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(listGetHashCodeDll, _testHostPolicy));

            string immArrGetHashCodeDll = EmitCustomPe("ImmArrGetHashCode", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle immRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System.Collections.Immutable"), mb.GetOrAddString("ImmutableArray`1"));
                var tsBlob = new BlobBuilder();
                var tsEnc = new BlobEncoder(tsBlob).TypeSpecificationSignature().GenericInstantiation(immRef, 1, isValueType: true);
                tsEnc.AddArgument().Int32();
                TypeSpecificationHandle immIntSpec = mb.AddTypeSpecification(mb.GetOrAddBlob(tsBlob));
                var sig = new BlobBuilder();
                new BlobEncoder(sig).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Type().Int32(), p => { });
                mb.AddMemberReference(immIntSpec, mb.GetOrAddString("GetHashCode"), mb.GetOrAddBlob(sig));
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(immArrGetHashCodeDll, _testHostPolicy));

            string structNoOverrideGetHashCodeDll = EmitCustomPe("StructNoOverrideHash", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle vtRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("ValueType"));
                TypeDefinitionHandle myStruct = mb.AddTypeDefinition(
                    TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout,
                    default,
                    mb.GetOrAddString("PlainStruct"),
                    vtRef,
                    MetadataTokens.FieldDefinitionHandle(1),
                    MetadataTokens.MethodDefinitionHandle(2));
                var sig = new BlobBuilder();
                new BlobEncoder(sig).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Type().Int32(), p => { });
                mb.AddMemberReference(myStruct, mb.GetOrAddString("GetHashCode"), mb.GetOrAddBlob(sig));
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(structNoOverrideGetHashCodeDll, _testHostPolicy));

            // Allowed deterministic GetHashCode on primitives in C#, plus TimeSpan/Vector3/user-struct-with-override MemberRefs
            string allowedHashDll = CompileCSharpDll("AllowedHash", @"
using GameCult.Valhalla.Tests;
public sealed class AllowedHashBot : ITestAuditBrain
{
    private static readonly int s_bias = 3;
    public int Evaluate(int x)
    {
        return x.GetHashCode() ^ ((long)x).GetHashCode() ^ ((double)x).GetHashCode() ^ (x > 0).GetHashCode() ^ 'a'.GetHashCode() ^ s_bias;
    }
}", _thisAsmPath);
            using (IsolatedSubmissionHandle<ITestAuditBrain> okHash =
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(allowedHashDll, _testHostPolicy))
            {
                okHash.CreateInstance().Evaluate(7);
            }

            string allowedMemberRefHashDll = EmitCustomPe("AllowedMemberRefHash", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle tsRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("TimeSpan"));
                TypeReferenceHandle vtRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("ValueType"));
                var hcSig = new BlobBuilder();
                new BlobEncoder(hcSig).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Type().Int32(), p => { });
                BlobHandle hcSigHandle = mb.GetOrAddBlob(hcSig);
                mb.AddMemberReference(tsRef, mb.GetOrAddString("GetHashCode"), hcSigHandle);

                MethodDefinitionHandle structHcMethod = mb.AddMethodDefinition(
                    MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
                    MethodImplAttributes.IL | MethodImplAttributes.Managed,
                    mb.GetOrAddString("GetHashCode"),
                    hcSigHandle,
                    bodyOffset: WriteTinyMethodBody(il, new byte[] { 0x17, 0x2A }),
                    MetadataTokens.ParameterHandle(1));
                TypeDefinitionHandle detStruct = mb.AddTypeDefinition(
                    TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout,
                    default,
                    mb.GetOrAddString("DetStruct"),
                    vtRef,
                    MetadataTokens.FieldDefinitionHandle(1),
                    structHcMethod);
                mb.AddMemberReference(detStruct, mb.GetOrAddString("GetHashCode"), hcSigHandle);
            });
            var allowedMemberRefEx = Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(allowedMemberRefHashDll, _testHostPolicy));
            allowedMemberRefEx!.Message.Should().Contain("No public concrete implementation");

            // 6. .cctor validation: missing SpecialName, parameterized .cctor, cross-type stsfld, and explicit call/callvirt/ldftn to .cctor
            string cctorNoSpecialNameDll = EmitCustomPe("CctorNoSpecialName", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle objRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("Object"));
                var fieldSig = new BlobBuilder();
                new BlobEncoder(fieldSig).FieldSignature().Int32();
                FieldDefinitionHandle fHandle = mb.AddFieldDefinition(
                    FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.InitOnly,
                    mb.GetOrAddString("S"),
                    mb.GetOrAddBlob(fieldSig));
                int fieldTok = MetadataTokens.GetToken(fHandle);
                byte[] cctorIl = { 0x17, 0x80, (byte)fieldTok, (byte)(fieldTok >> 8), (byte)(fieldTok >> 16), (byte)(fieldTok >> 24), 0x2A };
                var sig = new BlobBuilder();
                new BlobEncoder(sig).MethodSignature(isInstanceMethod: false).Parameters(0, r => r.Void(), p => { });
                mb.AddMethodDefinition(
                    MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.RTSpecialName,
                    MethodImplAttributes.IL | MethodImplAttributes.Managed,
                    mb.GetOrAddString(".cctor"),
                    mb.GetOrAddBlob(sig),
                    bodyOffset: WriteTinyMethodBody(il, cctorIl),
                    MetadataTokens.ParameterHandle(1));
                mb.AddTypeDefinition(
                    TypeAttributes.Public,
                    default,
                    mb.GetOrAddString("Holder"),
                    objRef,
                    fHandle,
                    MetadataTokens.MethodDefinitionHandle(2));
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(cctorNoSpecialNameDll, _testHostPolicy));

            string paramCctorDll = EmitCustomPe("ParamCctor", (mb, il) =>
            {
                EmitMinimalValidBody(mb, il);
                var sig = new BlobBuilder();
                new BlobEncoder(sig).MethodSignature(isInstanceMethod: false).Parameters(1, r => r.Void(), p => p.AddParameter().Type().Int32());
                mb.AddMethodDefinition(
                    MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                    MethodImplAttributes.IL | MethodImplAttributes.Managed,
                    mb.GetOrAddString(".cctor"),
                    mb.GetOrAddBlob(sig),
                    bodyOffset: WriteTinyMethodBody(il, new byte[] { 0x2A }),
                    MetadataTokens.ParameterHandle(1));
            });
            var paramCctorEx = Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(paramCctorDll, _testHostPolicy));
            paramCctorEx!.Message.Should().Contain(".cctor");

            string crossTypeStsfldDll = EmitCustomPe("CrossTypeStsfld", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle objRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("Object"));
                var fieldSig = new BlobBuilder();
                new BlobEncoder(fieldSig).FieldSignature().Int32();
                FieldDefinitionHandle targetField = mb.AddFieldDefinition(
                    FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.InitOnly,
                    mb.GetOrAddString("X"),
                    mb.GetOrAddBlob(fieldSig));
                int fTok = MetadataTokens.GetToken(targetField);
                byte[] triggerIl = { 0x17, 0x80, (byte)fTok, (byte)(fTok >> 8), (byte)(fTok >> 16), (byte)(fTok >> 24), 0x2A };
                var sig = new BlobBuilder();
                new BlobEncoder(sig).MethodSignature(isInstanceMethod: false).Parameters(0, r => r.Void(), p => { });
                MethodDefinitionHandle triggerCctor = mb.AddMethodDefinition(
                    MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                    MethodImplAttributes.IL | MethodImplAttributes.Managed,
                    mb.GetOrAddString(".cctor"),
                    mb.GetOrAddBlob(sig),
                    bodyOffset: WriteTinyMethodBody(il, triggerIl),
                    MetadataTokens.ParameterHandle(1));
                mb.AddTypeDefinition(
                    TypeAttributes.Public,
                    default,
                    mb.GetOrAddString("Target"),
                    objRef,
                    targetField,
                    triggerCctor);
                mb.AddTypeDefinition(
                    TypeAttributes.Public,
                    default,
                    mb.GetOrAddString("Trigger"),
                    objRef,
                    MetadataTokens.FieldDefinitionHandle(2),
                    triggerCctor);
            });
            var crossEx = Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(crossTypeStsfldDll, _testHostPolicy));
            crossEx!.Message.Should().Contain("another type");

            byte[] cctorCallOpcodes = { 0x28, 0x6F }; // call, callvirt
            foreach (byte callOp in cctorCallOpcodes)
            {
                string explicitCallCctorDll = EmitCustomPe($"ExplicitCctor_{callOp:X2}", (mb, il) =>
                {
                    int cctorTok = MetadataTokens.GetToken(MetadataTokens.MethodDefinitionHandle(2));
                    EmitMinimalValidBody(mb, il, ilBytes: new byte[]
                    {
                        callOp, (byte)cctorTok, (byte)(cctorTok >> 8), (byte)(cctorTok >> 16), (byte)(cctorTok >> 24), 0x2A
                    });
                    var sig = new BlobBuilder();
                    new BlobEncoder(sig).MethodSignature(isInstanceMethod: false).Parameters(0, r => r.Void(), p => { });
                    mb.AddMethodDefinition(
                        MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                        MethodImplAttributes.IL | MethodImplAttributes.Managed,
                        mb.GetOrAddString(".cctor"),
                        mb.GetOrAddBlob(sig),
                        bodyOffset: WriteTinyMethodBody(il, new byte[] { 0x2A }),
                        MetadataTokens.ParameterHandle(1));
                });
                Assert.Throws<ValhallaAuditViolationException>(() =>
                    ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(explicitCallCctorDll, _testHostPolicy));
            }

            string ldftnCctorDll = EmitCustomPe("LdftnCctor", (mb, il) =>
            {
                int cctorTok = MetadataTokens.GetToken(MetadataTokens.MethodDefinitionHandle(2));
                EmitMinimalValidBody(mb, il, ilBytes: new byte[]
                {
                    0xFE, 0x06, (byte)cctorTok, (byte)(cctorTok >> 8), (byte)(cctorTok >> 16), (byte)(cctorTok >> 24), 0x26, 0x2A
                });
                var sig = new BlobBuilder();
                new BlobEncoder(sig).MethodSignature(isInstanceMethod: false).Parameters(0, r => r.Void(), p => { });
                mb.AddMethodDefinition(
                    MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                    MethodImplAttributes.IL | MethodImplAttributes.Managed,
                    mb.GetOrAddString(".cctor"),
                    mb.GetOrAddBlob(sig),
                    bodyOffset: WriteTinyMethodBody(il, new byte[] { 0x2A }),
                    MetadataTokens.ParameterHandle(1));
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(ldftnCctorDll, _testHostPolicy));

            // 7. Sibling exempted Roslyn attribute (NullableAttribute) cannot be instantiated via newobj in IL
            string sibNullDir = CreateSubDir("sib_nullable");
            CompileCSharpDll("NullSib", @"
#nullable enable
public sealed class SibType { public string? Name { get; set; } }
", Array.Empty<string>(), outputDir: sibNullDir);
            string mainSibNullableIlDll = EmitCustomPe("MainSibNullIl", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = mb.AddAssemblyReference(mb.GetOrAddString("System.Runtime"), new Version(8, 0, 0, 0), default, default, default, default);
                TypeReferenceHandle objRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("Object"));
                AssemblyReferenceHandle sibRef = mb.AddAssemblyReference(mb.GetOrAddString("NullSib"), new Version(1, 0, 0, 0), default, default, default, default);
                TypeReferenceHandle sibNullableRef = mb.AddTypeReference(sibRef, mb.GetOrAddString("System.Runtime.CompilerServices"), mb.GetOrAddString("NullableAttribute"));
                var ctorSig = new BlobBuilder();
                new BlobEncoder(ctorSig).MethodSignature(isInstanceMethod: true).Parameters(1, r => r.Void(), p => p.AddParameter().Type().Byte());
                MemberReferenceHandle nullableCtor = mb.AddMemberReference(sibNullableRef, mb.GetOrAddString(".ctor"), mb.GetOrAddBlob(ctorSig));
                int ctorTok = MetadataTokens.GetToken(nullableCtor);

                mb.AddTypeDefinition(default, default, mb.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
                mb.AddTypeDefinition(TypeAttributes.Public | TypeAttributes.Sealed, mb.GetOrAddString("Dummy"), mb.GetOrAddString("Bot"), objRef, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

                var runSig = new BlobBuilder();
                new BlobEncoder(runSig).MethodSignature(isInstanceMethod: false).Parameters(0, r => r.Void(), p => { });
                byte[] runIl = { 0x17, 0x73, (byte)ctorTok, (byte)(ctorTok >> 8), (byte)(ctorTok >> 16), (byte)(ctorTok >> 24), 0x26, 0x2A };
                mb.AddMethodDefinition(
                    MethodAttributes.Public | MethodAttributes.Static,
                    MethodImplAttributes.IL | MethodImplAttributes.Managed,
                    mb.GetOrAddString("Run"),
                    mb.GetOrAddBlob(runSig),
                    bodyOffset: WriteTinyMethodBody(il, runIl),
                    MetadataTokens.ParameterHandle(1));
            }, outputDir: sibNullDir);
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(mainSibNullableIlDll, _testHostPolicy));
        }

        [Test]
        public void CutV1cS2_UnloadLeak_InvalidAsmName_CctorSig_And_GetHashCodeConstrained_AreEnforced()
        {
            // 1. Multi-assembly bundle with pre-loaded sibling must unload cleanly (WeakReference.IsAlive == false)
            string unloadSibDir = CreateSubDir("unload_sib");
            string unloadSibDll = CompileCSharpDll("UnloadSib", "public static class SibMath { public static int Add(int a, int b) => a + b; }", Array.Empty<string>(), outputDir: unloadSibDir);
            string unloadMainDll = CompileCSharpDll("UnloadMain", @"
using GameCult.Valhalla.Tests;
public sealed class UnloadMainBot : ITestAuditBrain
{
    public int Evaluate(int x) => SibMath.Add(x, 5);
}", new[] { _thisAsmPath, unloadSibDll }, outputDir: unloadSibDir);

            WeakReference multiSibWeakRef = LoadExecuteAndUnload(unloadMainDll, _testHostPolicy, out int multiRes, out _);
            multiRes.Should().Be(15);
            for (int i = 0; i < 20 && multiSibWeakRef.IsAlive; i++)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            }
            multiSibWeakRef.IsAlive.Should().BeFalse("multi-assembly collectible ALC must not pin _loadedSiblings");

            // 2. Sibling assembly names with ',' or '=' must fail closed with ValhallaAuditViolationException
            foreach (string badRefName in new[] { "Weird,Bad", "Weird=Bad" })
            {
                string badNameDll = EmitCustomPe("BadSibRefName", (mb, il) =>
                {
                    EmitMinimalValidBody(mb, il);
                    mb.AddAssemblyReference(mb.GetOrAddString(badRefName), new Version(1, 0, 0, 0), default, default, default, default);
                });
                Assert.Throws<ValhallaAuditViolationException>(() =>
                    ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(badNameDll, _testHostPolicy));
            }

            // 3. HasThis and VarArgs .cctor signatures must be rejected by static .cctor validation
            string hasThisCctorDll = EmitCustomPe("HasThisCctor", (mb, il) =>
            {
                EmitMinimalValidBody(mb, il);
                var sig = new BlobBuilder();
                new BlobEncoder(sig).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Void(), p => { });
                mb.AddMethodDefinition(
                    MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                    MethodImplAttributes.IL | MethodImplAttributes.Managed,
                    mb.GetOrAddString(".cctor"),
                    mb.GetOrAddBlob(sig),
                    bodyOffset: WriteTinyMethodBody(il, new byte[] { 0x2A }),
                    MetadataTokens.ParameterHandle(1));
            });
            var hasThisEx = Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(hasThisCctorDll, _testHostPolicy));
            hasThisEx!.Message.Should().Contain(".cctor");

            string varargCctorDll = EmitCustomPe("VarargCctor", (mb, il) =>
            {
                EmitMinimalValidBody(mb, il);
                var sig = new BlobBuilder();
                new BlobEncoder(sig).MethodSignature(SignatureCallingConvention.VarArgs, genericParameterCount: 0, isInstanceMethod: false).Parameters(0, r => r.Void(), p => { });
                mb.AddMethodDefinition(
                    MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                    MethodImplAttributes.IL | MethodImplAttributes.Managed,
                    mb.GetOrAddString(".cctor"),
                    mb.GetOrAddBlob(sig),
                    bodyOffset: WriteTinyMethodBody(il, new byte[] { 0x2A }),
                    MetadataTokens.ParameterHandle(1));
            });
            var varargCctorEx = Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(varargCctorDll, _testHostPolicy));
            varargCctorEx!.Message.Should().Contain(".cctor");

            // 4. Decoy generic / vararg / NewSlot GetHashCode overrides must NOT satisfy IsTypeWithoutGetHashCodeOverride
            string genericSpoofDll = EmitCustomPe("GenericGetHashCodeSpoof", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle objRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("Object"));
                var genSig = new BlobBuilder();
                new BlobEncoder(genSig).MethodSignature(genericParameterCount: 1, isInstanceMethod: true).Parameters(0, r => r.Type().Int32(), p => { });
                MethodDefinitionHandle spoofMethod = mb.AddMethodDefinition(
                    MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
                    MethodImplAttributes.IL | MethodImplAttributes.Managed,
                    mb.GetOrAddString("GetHashCode"),
                    mb.GetOrAddBlob(genSig),
                    bodyOffset: WriteTinyMethodBody(il, new byte[] { 0x17, 0x2A }),
                    MetadataTokens.ParameterHandle(1));
                mb.AddGenericParameter(spoofMethod, GenericParameterAttributes.None, mb.GetOrAddString("T"), 0);
                TypeDefinitionHandle spoofType = mb.AddTypeDefinition(
                    TypeAttributes.Public,
                    default,
                    mb.GetOrAddString("SpoofClass"),
                    objRef,
                    MetadataTokens.FieldDefinitionHandle(1),
                    spoofMethod);
                var mrSig = new BlobBuilder();
                new BlobEncoder(mrSig).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Type().Int32(), p => { });
                mb.AddMemberReference(spoofType, mb.GetOrAddString("GetHashCode"), mb.GetOrAddBlob(mrSig));
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(genericSpoofDll, _testHostPolicy));

            string varargSpoofDll = EmitCustomPe("VarargGetHashCodeSpoof", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle objRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("Object"));
                var vSig = new BlobBuilder();
                new BlobEncoder(vSig).MethodSignature(SignatureCallingConvention.VarArgs, genericParameterCount: 0, isInstanceMethod: true).Parameters(0, r => r.Type().Int32(), p => { });
                MethodDefinitionHandle spoofMethod = mb.AddMethodDefinition(
                    MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
                    MethodImplAttributes.IL | MethodImplAttributes.Managed,
                    mb.GetOrAddString("GetHashCode"),
                    mb.GetOrAddBlob(vSig),
                    bodyOffset: WriteTinyMethodBody(il, new byte[] { 0x17, 0x2A }),
                    MetadataTokens.ParameterHandle(1));
                TypeDefinitionHandle spoofType = mb.AddTypeDefinition(
                    TypeAttributes.Public,
                    default,
                    mb.GetOrAddString("VarargSpoofClass"),
                    objRef,
                    MetadataTokens.FieldDefinitionHandle(1),
                    spoofMethod);
                var mrSig = new BlobBuilder();
                new BlobEncoder(mrSig).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Type().Int32(), p => { });
                mb.AddMemberReference(spoofType, mb.GetOrAddString("GetHashCode"), mb.GetOrAddBlob(mrSig));
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(varargSpoofDll, _testHostPolicy));

            string newSlotSpoofDll = EmitCustomPe("NewSlotGetHashCodeSpoof", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle vtRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("ValueType"));
                var hcSig = new BlobBuilder();
                new BlobEncoder(hcSig).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Type().Int32(), p => { });
                BlobHandle hcBlob = mb.GetOrAddBlob(hcSig);
                MethodDefinitionHandle newSlotMethod = mb.AddMethodDefinition(
                    MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.NewSlot | MethodAttributes.HideBySig,
                    MethodImplAttributes.IL | MethodImplAttributes.Managed,
                    mb.GetOrAddString("GetHashCode"),
                    hcBlob,
                    bodyOffset: WriteTinyMethodBody(il, new byte[] { 0x17, 0x2A }),
                    MetadataTokens.ParameterHandle(1));
                TypeDefinitionHandle spoofStruct = mb.AddTypeDefinition(
                    TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout,
                    default,
                    mb.GetOrAddString("NewSlotStruct"),
                    vtRef,
                    MetadataTokens.FieldDefinitionHandle(1),
                    newSlotMethod);
                mb.AddMemberReference(spoofStruct, mb.GetOrAddString("GetHashCode"), hcBlob);
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(newSlotSpoofDll, _testHostPolicy));

            // 5. Real C# Roslyn-compiled constrained.<T> + callvirt Object::GetHashCode MUST pass for TimeSpan and UserStructOvr (plus primitives),
            //    while System.Numerics (per-process seeded HashCode.Combine), unoverridden struct, class virtual dispatch, unconstrained ((object)x).GetHashCode(), generic T.GetHashCode(), and branch-into-prefix fail.
            string constrainedAllowedDll = CompileCSharpDll("ConstrainedAllowedHash", @"
using System;
using GameCult.Valhalla.Tests;
public struct UserStructOvr
{
    public int V;
    public override int GetHashCode() => V * 31 + 7;
}
public sealed class ConstrainedAllowedHashBot : ITestAuditBrain
{
    public int Evaluate(int x)
    {
        var ts = TimeSpan.FromTicks(x);
        var us = new UserStructOvr { V = x };
        return ts.GetHashCode() ^ us.GetHashCode() ^ x.GetHashCode() ^ ((decimal)x).GetHashCode();
    }
}", _thisAsmPath);
            using (IsolatedSubmissionHandle<ITestAuditBrain> okConstrained =
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(constrainedAllowedDll, _testHostPolicy))
            {
                int r1 = okConstrained.CreateInstance().Evaluate(11);
                int r2 = okConstrained.CreateInstance().Evaluate(11);
                r1.Should().Be(r2);
            }

            string[] badCSharpGetHashCodes =
            {
                "public struct PlainS { public int V; } public sealed class B : ITestAuditBrain { public int Evaluate(int x) { var s = new PlainS { V = x }; return s.GetHashCode(); } }",
                "public sealed class UserClassOvr { public override int GetHashCode() => 42; } public sealed class B : ITestAuditBrain { public int Evaluate(int x) => new UserClassOvr().GetHashCode(); }",
                "public sealed class B : ITestAuditBrain { public int Evaluate(int x) => ((object)x).GetHashCode(); }",
                "public sealed class B : ITestAuditBrain { private static int H<T>(T v) where T : notnull => v.GetHashCode(); public int Evaluate(int x) => H(x); }",
                "public sealed class B : ITestAuditBrain { public int Evaluate(int x) => new System.Numerics.Vector3(x, 1f, 2f).GetHashCode(); }",
                "public sealed class B : ITestAuditBrain { public int Evaluate(int x) => System.Numerics.Matrix4x4.Identity.GetHashCode(); }",
                "public sealed class B : ITestAuditBrain { public int Evaluate(int x) => System.Numerics.Quaternion.Identity.GetHashCode(); }"
            };
            for (int i = 0; i < badCSharpGetHashCodes.Length; i++)
            {
                string badSrc = "using GameCult.Valhalla.Tests;\n" + badCSharpGetHashCodes[i];
                string badDll = CompileCSharpDll($"BadCSharpHash_{i}", badSrc, _thisAsmPath);
                Assert.Throws<ValhallaAuditViolationException>(() =>
                    ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(badDll, _testHostPolicy),
                    $"Expected GetHashCode rejection for C# case #{i}");
            }

            // Branch-into-prefix: br.s over constrained. TimeSpan directly to callvirt Object::GetHashCode must be rejected
            string branchIntoPrefixDll = EmitCustomPe("BranchIntoConstrainedPrefix", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = mb.AddAssemblyReference(mb.GetOrAddString("System.Runtime"), new Version(8, 0, 0, 0), default, default, default, default);
                TypeReferenceHandle objRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("Object"));
                TypeReferenceHandle tsRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("TimeSpan"));
                var hcSig = new BlobBuilder();
                new BlobEncoder(hcSig).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Type().Int32(), p => { });
                MemberReferenceHandle objHc = mb.AddMemberReference(objRef, mb.GetOrAddString("GetHashCode"), mb.GetOrAddBlob(hcSig));
                int tsTok = MetadataTokens.GetToken(tsRef);
                int hcTok = MetadataTokens.GetToken(objHc);

                mb.AddTypeDefinition(default, default, mb.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
                mb.AddTypeDefinition(TypeAttributes.Public | TypeAttributes.Sealed, mb.GetOrAddString("Dummy"), mb.GetOrAddString("Bot"), objRef, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

                // ldnull; br.s +6 (skips 6-byte constrained. TimeSpan); constrained. TimeSpan; callvirt Object::GetHashCode; pop; ret
                byte[] badIl =
                {
                    0x14,
                    0x2B, 0x06,
                    0xFE, 0x16, (byte)tsTok, (byte)(tsTok >> 8), (byte)(tsTok >> 16), (byte)(tsTok >> 24),
                    0x6F, (byte)hcTok, (byte)(hcTok >> 8), (byte)(hcTok >> 16), (byte)(hcTok >> 24),
                    0x26, 0x2A
                };
                var runSig = new BlobBuilder();
                new BlobEncoder(runSig).MethodSignature(isInstanceMethod: false).Parameters(0, r => r.Void(), p => { });
                mb.AddMethodDefinition(
                    MethodAttributes.Public | MethodAttributes.Static,
                    MethodImplAttributes.IL | MethodImplAttributes.Managed,
                    mb.GetOrAddString("Run"),
                    mb.GetOrAddBlob(runSig),
                    bodyOffset: WriteTinyMethodBody(il, badIl),
                    MetadataTokens.ParameterHandle(1));
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(branchIntoPrefixDll, _testHostPolicy));
        }

        [Test]
        public void CutV1cS3_RawSignatureModReqModOpt_ExplicitThis_And_SealedValueType_AreEnforced()
        {
            // 1. modreq & modopt GetHashCode decoys on a class must NOT satisfy IsTypeWithoutGetHashCodeOverride
            foreach (bool isOptional in new[] { false, true })
            {
                string classModDll = EmitCustomPe($"ClassMod_{(isOptional ? "Opt" : "Req")}", (mb, il) =>
                {
                    AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                    TypeReferenceHandle objRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("Object"));
                    TypeReferenceHandle inAttr = mb.AddTypeReference(sysRt, mb.GetOrAddString("System.Runtime.InteropServices"), mb.GetOrAddString("InAttribute"));

                    var modSig = new BlobBuilder();
                    var enc = new BlobEncoder(modSig).MethodSignature(isInstanceMethod: true);
                    enc.Parameters(0, r =>
                    {
                        r.CustomModifiers().AddModifier(inAttr, isOptional: isOptional);
                        r.Type().Int32();
                    }, p => { });

                    MethodDefinitionHandle spoofMethod = mb.AddMethodDefinition(
                        MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
                        MethodImplAttributes.IL | MethodImplAttributes.Managed,
                        mb.GetOrAddString("GetHashCode"),
                        mb.GetOrAddBlob(modSig),
                        bodyOffset: WriteTinyMethodBody(il, new byte[] { 0x17, 0x2A }),
                        MetadataTokens.ParameterHandle(1));
                    TypeDefinitionHandle spoofType = mb.AddTypeDefinition(
                        TypeAttributes.Public,
                        default,
                        mb.GetOrAddString("SpoofModClass"),
                        objRef,
                        MetadataTokens.FieldDefinitionHandle(1),
                        spoofMethod);

                    var mrSig = new BlobBuilder();
                    new BlobEncoder(mrSig).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Type().Int32(), p => { });
                    mb.AddMemberReference(spoofType, mb.GetOrAddString("GetHashCode"), mb.GetOrAddBlob(mrSig));
                });
                Assert.Throws<ValhallaAuditViolationException>(() =>
                    ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(classModDll, _testHostPolicy));
            }

            // 2. modreq & modopt GetHashCode decoys on a struct via constrained.<Struct> + callvirt Object::GetHashCode must fail
            foreach (bool isOptional in new[] { false, true })
            {
                string structModDll = EmitCustomPe($"StructMod_{(isOptional ? "Opt" : "Req")}", (mb, il) =>
                {
                    AssemblyReferenceHandle sysRt = mb.AddAssemblyReference(mb.GetOrAddString("System.Runtime"), new Version(8, 0, 0, 0), default, default, default, default);
                    TypeReferenceHandle objRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("Object"));
                    TypeReferenceHandle vtRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("ValueType"));
                    TypeReferenceHandle inAttr = mb.AddTypeReference(sysRt, mb.GetOrAddString("System.Runtime.InteropServices"), mb.GetOrAddString("InAttribute"));

                    var modSig = new BlobBuilder();
                    var enc = new BlobEncoder(modSig).MethodSignature(isInstanceMethod: true);
                    enc.Parameters(0, r =>
                    {
                        r.CustomModifiers().AddModifier(inAttr, isOptional: isOptional);
                        r.Type().Int32();
                    }, p => { });

                    var mrSig = new BlobBuilder();
                    new BlobEncoder(mrSig).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Type().Int32(), p => { });
                    MemberReferenceHandle objHc = mb.AddMemberReference(objRef, mb.GetOrAddString("GetHashCode"), mb.GetOrAddBlob(mrSig));
                    int objHcTok = MetadataTokens.GetToken(objHc);

                    mb.AddTypeDefinition(default, default, mb.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

                    MethodDefinitionHandle spoofStructHc = mb.AddMethodDefinition(
                        MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
                        MethodImplAttributes.IL | MethodImplAttributes.Managed,
                        mb.GetOrAddString("GetHashCode"),
                        mb.GetOrAddBlob(modSig),
                        bodyOffset: WriteTinyMethodBody(il, new byte[] { 0x17, 0x2A }),
                        MetadataTokens.ParameterHandle(1));
                    TypeDefinitionHandle spoofStruct = mb.AddTypeDefinition(
                        TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout,
                        default,
                        mb.GetOrAddString("SpoofModStruct"),
                        vtRef,
                        MetadataTokens.FieldDefinitionHandle(1),
                        spoofStructHc);
                    int structTok = MetadataTokens.GetToken(spoofStruct);

                    byte[] runIl =
                    {
                        0x14,
                        0xFE, 0x16, (byte)structTok, (byte)(structTok >> 8), (byte)(structTok >> 16), (byte)(structTok >> 24),
                        0x6F, (byte)objHcTok, (byte)(objHcTok >> 8), (byte)(objHcTok >> 16), (byte)(objHcTok >> 24),
                        0x26, 0x2A
                    };
                    var runSig = new BlobBuilder();
                    new BlobEncoder(runSig).MethodSignature(isInstanceMethod: false).Parameters(0, r => r.Void(), p => { });
                    mb.AddMethodDefinition(
                        MethodAttributes.Public | MethodAttributes.Static,
                        MethodImplAttributes.IL | MethodImplAttributes.Managed,
                        mb.GetOrAddString("Run"),
                        mb.GetOrAddBlob(runSig),
                        bodyOffset: WriteTinyMethodBody(il, runIl),
                        MetadataTokens.ParameterHandle(1));
                });
                Assert.Throws<ValhallaAuditViolationException>(() =>
                    ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(structModDll, _testHostPolicy));
            }

            // 3. ExplicitThis (0x60 0x00 0x08) and modreq-return Object::GetHashCode MemberRefs must be rejected statically
            string objHcExplicitThisDll = EmitCustomPe("ObjHcExplicitThis", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle objRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("Object"));
                var explicitSig = new BlobBuilder();
                explicitSig.WriteBytes(new byte[] { 0x60, 0x00, 0x08 });
                mb.AddMemberReference(objRef, mb.GetOrAddString("GetHashCode"), mb.GetOrAddBlob(explicitSig));
            });
            var expEx = Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(objHcExplicitThisDll, _testHostPolicy));
            expEx!.Message.Should().Contain("System.Object.GetHashCode");

            string objHcModReqDll = EmitCustomPe("ObjHcModReq", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                TypeReferenceHandle objRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("Object"));
                TypeReferenceHandle inAttr = mb.AddTypeReference(sysRt, mb.GetOrAddString("System.Runtime.InteropServices"), mb.GetOrAddString("InAttribute"));
                var modSig = new BlobBuilder();
                var enc = new BlobEncoder(modSig).MethodSignature(isInstanceMethod: true);
                enc.Parameters(0, r =>
                {
                    r.CustomModifiers().AddModifier(inAttr, isOptional: false);
                    r.Type().Int32();
                }, p => { });
                mb.AddMemberReference(objRef, mb.GetOrAddString("GetHashCode"), mb.GetOrAddBlob(modSig));
            });
            var modMrEx = Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(objHcModReqDll, _testHostPolicy));
            modMrEx!.Message.Should().Contain("System.Object.GetHashCode");

            // 4. Non-sealed class extending System.ValueType must fail IsUserValueType
            string nonSealedVtDll = EmitCustomPe("NonSealedValueType", (mb, il) =>
            {
                AssemblyReferenceHandle sysRt = mb.AddAssemblyReference(mb.GetOrAddString("System.Runtime"), new Version(8, 0, 0, 0), default, default, default, default);
                TypeReferenceHandle objRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("Object"));
                TypeReferenceHandle vtRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("ValueType"));

                var hcSig = new BlobBuilder();
                new BlobEncoder(hcSig).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Type().Int32(), p => { });
                BlobHandle hcBlob = mb.GetOrAddBlob(hcSig);
                MemberReferenceHandle objHc = mb.AddMemberReference(objRef, mb.GetOrAddString("GetHashCode"), hcBlob);
                int objHcTok = MetadataTokens.GetToken(objHc);

                mb.AddTypeDefinition(default, default, mb.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

                MethodDefinitionHandle fakeVtHc = mb.AddMethodDefinition(
                    MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
                    MethodImplAttributes.IL | MethodImplAttributes.Managed,
                    mb.GetOrAddString("GetHashCode"),
                    hcBlob,
                    bodyOffset: WriteTinyMethodBody(il, new byte[] { 0x17, 0x2A }),
                    MetadataTokens.ParameterHandle(1));
                TypeDefinitionHandle fakeVt = mb.AddTypeDefinition(
                    TypeAttributes.Public, // intentionally NOT Sealed!
                    default,
                    mb.GetOrAddString("FakeVt"),
                    vtRef,
                    MetadataTokens.FieldDefinitionHandle(1),
                    fakeVtHc);
                int fakeVtTok = MetadataTokens.GetToken(fakeVt);

                byte[] runIl =
                {
                    0x14,
                    0xFE, 0x16, (byte)fakeVtTok, (byte)(fakeVtTok >> 8), (byte)(fakeVtTok >> 16), (byte)(fakeVtTok >> 24),
                    0x6F, (byte)objHcTok, (byte)(objHcTok >> 8), (byte)(objHcTok >> 16), (byte)(objHcTok >> 24),
                    0x26, 0x2A
                };
                var runSig = new BlobBuilder();
                new BlobEncoder(runSig).MethodSignature(isInstanceMethod: false).Parameters(0, r => r.Void(), p => { });
                mb.AddMethodDefinition(
                    MethodAttributes.Public | MethodAttributes.Static,
                    MethodImplAttributes.IL | MethodImplAttributes.Managed,
                    mb.GetOrAddString("Run"),
                    mb.GetOrAddBlob(runSig),
                    bodyOffset: WriteTinyMethodBody(il, runIl),
                    MetadataTokens.ParameterHandle(1));
            });
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(nonSealedVtDll, _testHostPolicy));

            // 5. ExplicitThis .cctor signatures (both 0x60 HasThis|ExplicitThis and 0x40 ExplicitThis-only) must be rejected by static .cctor validation
            foreach (byte cctorSigHeader in new byte[] { 0x60, 0x40 })
            {
                string explicitThisCctorDll = EmitCustomPe($"ExplicitThisCctor_{cctorSigHeader:X2}", (mb, il) =>
                {
                    EmitMinimalValidBody(mb, il);
                    var explicitSig = new BlobBuilder();
                    explicitSig.WriteBytes(new byte[] { cctorSigHeader, 0x00, 0x01 });
                    mb.AddMethodDefinition(
                        MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                        MethodImplAttributes.IL | MethodImplAttributes.Managed,
                        mb.GetOrAddString(".cctor"),
                        mb.GetOrAddBlob(explicitSig),
                        bodyOffset: WriteTinyMethodBody(il, new byte[] { 0x2A }),
                        MetadataTokens.ParameterHandle(1));
                });
                var cctorExpEx = Assert.Throws<ValhallaAuditViolationException>(() =>
                    ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(explicitThisCctorDll, _testHostPolicy));
                cctorExpEx!.Message.Should().Contain(".cctor");
            }

            // 6. Direct MemberRef targeting System.Numerics.Vector3/Matrix4x4/Quaternion.GetHashCode must be rejected
            foreach (string numericsTypeName in new[] { "Vector3", "Matrix4x4", "Quaternion" })
            {
                string numericsMrDll = EmitCustomPe($"NumericsMr_{numericsTypeName}", (mb, il) =>
                {
                    AssemblyReferenceHandle sysRt = EmitMinimalValidBody(mb, il);
                    TypeReferenceHandle numRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System.Numerics"), mb.GetOrAddString(numericsTypeName));
                    var hcSig = new BlobBuilder();
                    new BlobEncoder(hcSig).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Type().Int32(), p => { });
                    mb.AddMemberReference(numRef, mb.GetOrAddString("GetHashCode"), mb.GetOrAddBlob(hcSig));
                });
                Assert.Throws<ValhallaAuditViolationException>(() =>
                    ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(numericsMrDll, _testHostPolicy));
            }
        }

        [Test]
        public void Wave1C_AuditorBlocksEqualityComparerAndComparerDefault_AndSynchronizesHandleUnload()
        {
            // 1. EqualityComparer<T>.Default and Comparer<T>.Default must be blocked
            string eqComparerDll = CompileCSharpDll("EqComparerBot", @"
using System.Collections.Generic;
using GameCult.Valhalla.Tests;
public sealed class EqComparerBot : ITestAuditBrain
{
    public int Evaluate(int x) => EqualityComparer<string>.Default.GetHashCode(x.ToString(System.Globalization.CultureInfo.InvariantCulture));
}", _thisAsmPath);
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(eqComparerDll, _testHostPolicy));

            string comparerDll = CompileCSharpDll("ComparerBot", @"
using System.Collections.Generic;
using GameCult.Valhalla.Tests;
public sealed class ComparerBot : ITestAuditBrain
{
    public int Evaluate(int x) => Comparer<string>.Default.Compare(""a"", ""b"") + x;
}", _thisAsmPath);
            Assert.Throws<ValhallaAuditViolationException>(() =>
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(comparerDll, _testHostPolicy));

            // 2. Concurrent CreateInstance() + Unload() never races into NullReferenceException/ArgumentNullException
            string validBotDll = CompileCSharpDll("SyncUnloadBot", @"
using GameCult.Valhalla.Tests;
public sealed class SyncUnloadBot : ITestAuditBrain
{
    public int Evaluate(int x) => x * 2;
}", _thisAsmPath);
            for (int trial = 0; trial < 20; trial++)
            {
                using IsolatedSubmissionHandle<ITestAuditBrain> handle =
                    ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(validBotDll, _testHostPolicy);
                using var barrier = new System.Threading.Barrier(2);
                var t1 = System.Threading.Tasks.Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    try
                    {
                        ITestAuditBrain inst = handle.CreateInstance();
                        inst.Evaluate(3).Should().Be(6);
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                });
                var t2 = System.Threading.Tasks.Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    handle.Unload();
                });
                System.Threading.Tasks.Task.WaitAll(t1, t2);
            }

            // 3. Symlink sibling DLL pointing outside baseDir must be rejected
            string symDir = CreateSubDir("sym_bundle");
            string outsideDir = CreateSubDir("sym_outside");
            string sibSrc = "namespace SymSib { public static class Helper { public static int V() => 7; } }";
            string realSib = CompileCSharpDll("SymHelper", sibSrc, Array.Empty<string>(), outputDir: outsideDir);
            string symMain = CompileCSharpDll("SymMain", @"
using GameCult.Valhalla.Tests;
using SymSib;
public sealed class SymBot : ITestAuditBrain { public int Evaluate(int x) => Helper.V() + x; }",
                new[] { _thisAsmPath, realSib }, outputDir: symDir);

            string linkPath = Path.Combine(symDir, "SymHelper.dll");
            if (File.Exists(linkPath))
            {
                File.Delete(linkPath);
            }
            bool symlinkCreated = false;
            try
            {
                File.CreateSymbolicLink(linkPath, realSib);
                symlinkCreated = true;
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            if (symlinkCreated)
            {
                Assert.Throws<ValhallaAuditViolationException>(() =>
                    ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(symMain, _testHostPolicy));
            }
        }

        private enum ProbeState { Idle, Active }
        private enum ProbeVerb { Activate }

        [Test]
        public void PolicyDslCompiler_HashesOnlyOnSuccess_AndOntologyDigestIsCanonicalAcrossOntologyIds()
        {
            // Failed compile must NOT call ComputePolicyDslHash (must return false cleanly on null/bad DSL)
            ValhallaPolicyDslCompiler.TryCompilePolicyDsl(null, out PolicySubmissionResult? nullRes, out PolicyCompileError nullErr)
                .Should().BeFalse();
            nullRes.Should().BeNull();
            nullErr.HasError.Should().BeTrue();

            ValhallaPolicyDslCompiler.TryCompilePolicyDsl("this is not valid policy dsl", out PolicySubmissionResult? badRes, out PolicyCompileError badErr)
                .Should().BeFalse();
            badRes.Should().BeNull();
            badErr.HasError.Should().BeTrue();

            Assert.Throws<InvalidOperationException>(() => ValhallaPolicyDslCompiler.CompilePolicyDsl("bad dsl"));

            // Two independent SmartObjectOntology builds with identical schema -> different OntologyId, identical ComputeCanonicalDigest
            SmartObjectOntology ont1 = BuildSampleOntology(cost: 1.5f);
            SmartObjectOntology ont2 = BuildSampleOntology(cost: 1.5f);
            ont1.OntologyId.Should().NotBe(ont2.OntologyId);

            string d1 = ont1.ComputeCanonicalDigest();
            string d2 = ont2.ComputeCanonicalDigest();
            d1.Should().MatchRegex("^[0-9a-f]{64}$");
            d2.Should().Be(d1);

            SmartObjectOntology ontChanged = BuildSampleOntology(cost: 2.5f);
            ontChanged.ComputeCanonicalDigest().Should().NotBe(d1);

            const string validDsl = @"
policy ""raid_test"":
    rule go(when=nearest_objective.exists):
        interact_objective(nearest_objective, affordance=""activate"", reason_code=1)
";
            ValhallaPolicyDslCompiler.TryCompilePolicyDsl(validDsl, out PolicySubmissionResult? okRes, out PolicyCompileError okErr, ont1)
                .Should().BeTrue(okErr.ToString());
            okRes.Should().NotBeNull();
            okRes!.SourceSha256.Should().Be(BotEntryMeta.ComputePolicyDslHash(validDsl));
            okRes.OntologyDigest.Should().Be(d1);

            const string noOntDsl = @"
policy ""no_ont"":
    rule wait:
        hold(reason_code=2)
";
            PolicySubmissionResult noOntRes = ValhallaPolicyDslCompiler.CompilePolicyDsl(noOntDsl);
            noOntRes.OntologyDigest.Should().BeEmpty();
            noOntRes.SourceSha256.Should().Be(BotEntryMeta.ComputePolicyDslHash(noOntDsl));
        }

        [Test]
        public void Round2_OpcodeHardening_StaticReadOnlyValidation_And_LoadContextClone()
        {
            // 1. Pointer-forgery / native-int conversion opcodes & block/localloc ops must be rejected,
            //    while safe ldind.*/stind.* (Span<T>/ReadOnlySpan<T>/in/out) remain allowed (verified by ValidClosedWorldBot).
            byte[][] forbiddenPointerOps =
            {
                new byte[] { 0xD3, 0x2A }, // conv.i
                new byte[] { 0xE0, 0x2A }, // conv.u
                new byte[] { 0xD4, 0x2A }, // conv.ovf.i
                new byte[] { 0xD5, 0x2A }, // conv.ovf.u
                new byte[] { 0x8A, 0x2A }, // conv.ovf.i.un
                new byte[] { 0x8B, 0x2A }, // conv.ovf.u.un
                new byte[] { 0x7F, 0x01, 0x00, 0x00, 0x04, 0x26, 0x2A }, // ldsflda
                new byte[] { 0xFE, 0x0F, 0x2A }, // localloc
                new byte[] { 0xFE, 0x17, 0x2A }, // cpblk
                new byte[] { 0xFE, 0x18, 0x2A }  // initblk
            };
            for (int i = 0; i < forbiddenPointerOps.Length; i++)
            {
                byte[] ilSeq = forbiddenPointerOps[i];
                string badOpDll = EmitCustomPe($"BadPtrOp_{i}", (mb, il) => EmitMinimalValidBody(mb, il, ilBytes: ilSeq));
                var ex = Assert.Throws<ValhallaAuditViolationException>(() =>
                    ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(badOpDll, _testHostPolicy),
                    $"Forbidden pointer opcode sequence #{i} should be rejected");
                ex!.Message.Should().NotContain("No public concrete implementation");
            }

            // 2. Mutable static readonly reference-type fields must be rejected
            string[] badStaticReadonlySources =
            {
                @"using GameCult.Valhalla.Tests;
                  public sealed class ArrBot : ITestAuditBrain {
                      private static readonly int[] s_arr = new int[] { 1, 2 };
                      public int Evaluate(int x) => s_arr[0] + x;
                  }",
                @"using System.Collections.Generic;
                  using GameCult.Valhalla.Tests;
                  public sealed class ListBot : ITestAuditBrain {
                      private static readonly List<int> s_list = new List<int> { 1 };
                      public int Evaluate(int x) => s_list.Count + x;
                  }",
                @"using System.Collections.Generic;
                  using GameCult.Valhalla.Tests;
                  public sealed class DictBot : ITestAuditBrain {
                      private static readonly Dictionary<int, int> s_dict = new Dictionary<int, int>();
                      public int Evaluate(int x) => s_dict.Count + x;
                  }",
                @"using System.Collections.Immutable;
                  using GameCult.Valhalla.Tests;
                  public sealed class ImmMutableElemBot : ITestAuditBrain {
                      private static readonly ImmutableArray<int[]> s_bad = ImmutableArray<int[]>.Empty;
                      public int Evaluate(int x) => s_bad.Length + x;
                  }",
                @"using GameCult.Valhalla.Tests;
                  public struct BadStruct { public int[] Buffer; }
                  public sealed class BadStructStaticBot : ITestAuditBrain {
                      private static readonly BadStruct s_bad = new BadStruct { Buffer = new int[1] };
                      public int Evaluate(int x) => s_bad.Buffer.Length + x;
                  }",
                @"using System.Collections.Immutable;
                  using GameCult.Valhalla.Tests;
                  public readonly struct Box<T> { public readonly T Value; public Box(T v) { Value = v; } }
                  public readonly struct Outer<T> {
                      public readonly ImmutableArray<T> Items;
                      public readonly Box<T> Nested;
                      public Outer(ImmutableArray<T> items, Box<T> nested) { Items = items; Nested = nested; }
                  }
                  public sealed class BadGenericOuterBot : ITestAuditBrain {
                      private static readonly Outer<int[]> s_bad = new Outer<int[]>(ImmutableArray<int[]>.Empty, new Box<int[]>(new int[1]));
                      public int Evaluate(int x) { Outer<int[]> o = s_bad; return o.Nested.Value.Length + x; }
                  }"
            };
            for (int i = 0; i < badStaticReadonlySources.Length; i++)
            {
                string badStaticDll = CompileCSharpDll($"BadStaticReadonly_{i}", badStaticReadonlySources[i], _thisAsmPath);
                Assert.Throws<ValhallaAuditViolationException>(() =>
                    ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(badStaticDll, _testHostPolicy),
                    $"Mutable static readonly case #{i} should be rejected");
            }

            // 3. Immutable static readonly fields (string, primitive, enum, ImmutableArray<int>, pure & nested generic value-type structs) MUST pass
            string goodStaticSrc = @"
using System.Collections.Immutable;
using GameCult.Valhalla.Tests;
public enum Mode { Alpha = 1, Beta = 2 }
public readonly struct Box<T> { public readonly T Value; public Box(T v) { Value = v; } }
public readonly struct Outer<T>
{
    public readonly ImmutableArray<T> Items;
    public readonly Box<T> Nested;
    public Outer(ImmutableArray<T> items, Box<T> nested) { Items = items; Nested = nested; }
}
public readonly struct PurePoint
{
    public readonly int X;
    public readonly string Tag;
    public readonly ImmutableArray<int> Weights;
    public PurePoint(int x, string tag, ImmutableArray<int> weights) { X = x; Tag = tag; Weights = weights; }
}
public sealed class GoodStaticReadOnlyBot : ITestAuditBrain
{
    private static readonly string s_name = ""ok"";
    private static readonly int s_bias = 5;
    private static readonly Mode s_mode = Mode.Beta;
    private static readonly ImmutableArray<int> s_arr = ImmutableArray.Create(1, 2, 3);
    private static readonly PurePoint s_pt = new PurePoint(4, ""pt"", ImmutableArray.Create(9));
    private static readonly Outer<int> s_outer = new Outer<int>(ImmutableArray.Create(7), new Box<int>(8));
    public int Evaluate(int x)
    {
        ImmutableArray<int> arr = s_arr;
        PurePoint pt = s_pt;
        Outer<int> o = s_outer;
        return x + s_name.Length + s_bias + (int)s_mode + arr.Length + pt.X + pt.Tag.Length + pt.Weights[0] + o.Items[0] + o.Nested.Value;
    }
}";
            string goodStaticDll = CompileCSharpDll("GoodStaticReadOnly", goodStaticSrc, _thisAsmPath);
            using (IsolatedSubmissionHandle<ITestAuditBrain> goodHandle =
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(goodStaticDll, _testHostPolicy))
            {
                goodHandle.CreateInstance().Evaluate(1).Should().Be(1 + 2 + 5 + 2 + 3 + 4 + 2 + 9 + 7 + 8);
            }

            // 3b. 22-level diamond struct DAG on static readonly field runs in O(V+E) via memoization (2^22 without memoization would stall)
            var diamondSb = new StringBuilder();
            diamondSb.AppendLine("using GameCult.Valhalla.Tests;");
            diamondSb.AppendLine("public readonly struct D22 { public readonly int V; public D22(int v) { V = v; } }");
            for (int level = 21; level >= 0; level--)
            {
                diamondSb.AppendLine($"public readonly struct D{level} {{ public readonly D{level + 1} A; public readonly D{level + 1} B; }}");
            }
            string chain = string.Join(".", Enumerable.Repeat("A", 22));
            diamondSb.AppendLine($@"public sealed class DiamondStaticBot : ITestAuditBrain {{
                private static readonly D0 s_root = default;
                public int Evaluate(int x) {{ D0 r = s_root; return x + r.{chain}.V; }}
            }}");
            string diamondDll = CompileCSharpDll("DiamondStaticDag", diamondSb.ToString(), _thisAsmPath);
            var swDiamond = Stopwatch.StartNew();
            using (IsolatedSubmissionHandle<ITestAuditBrain> diamondHandle =
                ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestAuditBrain>(diamondDll, _testHostPolicy))
            {
                swDiamond.Stop();
                diamondHandle.CreateInstance().Evaluate(3).Should().Be(3);
                swDiamond.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
            }

            // 4. IsolatedBotLoadContext clones caller-supplied byte[] buffers in constructor
            string sibDll = CompileCSharpDll("ClonedSib", "public static class ClonedSibHelper { public static int V() => 42; }", Array.Empty<string>());
            byte[] callerBytes = File.ReadAllBytes(sibDll);
            var callerDict = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["ClonedSib"] = callerBytes
            };
            var alc = new IsolatedBotLoadContext(callerDict, _testHostPolicy);
            try
            {
                Array.Clear(callerBytes, 0, callerBytes.Length);
                Assembly loaded = alc.LoadFromAssemblyName(new AssemblyName("ClonedSib"));
                loaded.GetName().Name.Should().Be("ClonedSib");
            }
            finally
            {
                alc.Unload();
            }
        }

        private static SmartObjectOntology BuildSampleOntology(float cost)
        {
            var builder = new SmartObjectOntologyBuilder();
            SmartObjectArchetype<ProbeVerb> arch = builder.DefineArchetype<ProbeVerb>(interactionRange: 5.0f);
            StateVar<ProbeState> st = arch.AddStateVar<ProbeState>();
            arch.When(st.Is(ProbeState.Active), SmartObjectWorldEffects.ProvidesCover);
            arch.AddAffordance(
                ProbeVerb.Activate,
                when: st.Is(ProbeState.Idle),
                then: st.Set(ProbeState.Active),
                cost: cost,
                roles: new[] { new SmartObjectRoleDef("operator", EinheriCapabilities.InteractObjective) });
            return builder.Build();
        }

        private string CreateSubDir(string name)
        {
            string dir = Path.Combine(_tempRoot, name + "_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private string WriteBytes(string fileName, byte[] bytes)
        {
            string path = Path.Combine(_tempRoot, Guid.NewGuid().ToString("N").Substring(0, 8) + "_" + fileName);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        private string CompileCSharpDll(string assemblyName, string sourceCode, params string[] referencePaths)
            => CompileCSharpDll(assemblyName, sourceCode, referencePaths, outputDir: null);

        private string CompileCSharpDll(string assemblyName, string sourceCode, string[] referencePaths, string? outputDir)
        {
            string workDir = CreateSubDir("build_" + assemblyName);
            string csPath = Path.Combine(workDir, "Bot.cs");
            File.WriteAllText(csPath, sourceCode, Encoding.UTF8);

            var refsXml = new StringBuilder();
            for (int i = 0; i < referencePaths.Length; i++)
            {
                refsXml.AppendLine($@"    <Reference Include=""{Path.GetFileNameWithoutExtension(referencePaths[i])}""><HintPath>{referencePaths[i]}</HintPath></Reference>");
            }

            string outDir = outputDir ?? workDir;
            string csproj = $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <AssemblyName>{assemblyName}</AssemblyName>
    <Nullable>enable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <GenerateAssemblyInfo>true</GenerateAssemblyInfo>
    <OutDir>{outDir}\</OutDir>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include=""Bot.cs"" />
{refsXml}
  </ItemGroup>
</Project>";
            string csprojPath = Path.Combine(workDir, assemblyName + ".csproj");
            File.WriteAllText(csprojPath, csproj, Encoding.UTF8);

            var psi = new ProcessStartInfo("dotnet", $"build \"{csprojPath}\" -c Release --nologo -v q")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            using Process proc = Process.Start(psi)!;
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            if (proc.ExitCode != 0)
            {
                throw new InvalidOperationException($"Test C# compile failed for {assemblyName}:\n{stdout}\n{stderr}");
            }

            return Path.Combine(outDir, assemblyName + ".dll");
        }

        private string EmitCustomPe(string assemblyName, Action<MetadataBuilder, BlobBuilder> populate, bool includeAssemblyRow = true, string? outputDir = null)
        {
            var mb = new MetadataBuilder();
            mb.AddModule(
                0,
                mb.GetOrAddString(assemblyName + ".dll"),
                mb.GetOrAddGuid(Guid.NewGuid()),
                default,
                default);
            if (includeAssemblyRow)
            {
                mb.AddAssembly(
                    mb.GetOrAddString(assemblyName),
                    new Version(1, 0, 0, 0),
                    default,
                    default,
                    default,
                    AssemblyHashAlgorithm.Sha256);
            }

            var ilStream = new BlobBuilder();
            populate(mb, ilStream);

            var peHeader = new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll | Characteristics.ExecutableImage);
            var peBuilder = new ManagedPEBuilder(
                peHeader,
                new MetadataRootBuilder(mb),
                ilStream);
            var peBlob = new BlobBuilder();
            peBuilder.Serialize(peBlob);

            if (outputDir != null)
            {
                string target = Path.Combine(outputDir, assemblyName + ".dll");
                File.WriteAllBytes(target, peBlob.ToArray());
                return target;
            }
            return WriteBytes(assemblyName + ".dll", peBlob.ToArray());
        }

        private static int WriteTinyMethodBody(BlobBuilder ilStream, byte[] ilBytes)
        {
            int offset = ilStream.Count;
            ilStream.WriteByte((byte)((ilBytes.Length << 2) | 0x02));
            ilStream.WriteBytes(ilBytes);
            return offset;
        }

        private static AssemblyReferenceHandle EmitMinimalValidBody(MetadataBuilder mb, BlobBuilder ilStream, byte[]? ilBytes = null)
            => EmitMinimalValidBody(mb, ilStream, out _, ilBytes);

        private static AssemblyReferenceHandle EmitMinimalValidBody(
            MetadataBuilder mb,
            BlobBuilder ilStream,
            out MethodDefinitionHandle methodHandle,
            byte[]? ilBytes = null)
        {
            AssemblyReferenceHandle sysRt = mb.AddAssemblyReference(
                mb.GetOrAddString("System.Runtime"),
                new Version(8, 0, 0, 0),
                default,
                default,
                default,
                default);
            TypeReferenceHandle objRef = mb.AddTypeReference(sysRt, mb.GetOrAddString("System"), mb.GetOrAddString("Object"));

            // <Module> row 1
            mb.AddTypeDefinition(
                default,
                default,
                mb.GetOrAddString("<Module>"),
                default,
                MetadataTokens.FieldDefinitionHandle(1),
                MetadataTokens.MethodDefinitionHandle(1));

            // DummyType row 2
            mb.AddTypeDefinition(
                TypeAttributes.Public | TypeAttributes.Sealed,
                mb.GetOrAddString("CustomBot"),
                mb.GetOrAddString("Dummy"),
                objRef,
                MetadataTokens.FieldDefinitionHandle(1),
                MetadataTokens.MethodDefinitionHandle(1));

            var sig = new BlobBuilder();
            new BlobEncoder(sig).MethodSignature(isInstanceMethod: false).Parameters(0, r => r.Void(), p => { });

            int rva = ilBytes != null ? WriteTinyMethodBody(ilStream, ilBytes) : -1;
            methodHandle = mb.AddMethodDefinition(
                MethodAttributes.Public | MethodAttributes.Static,
                MethodImplAttributes.IL | MethodImplAttributes.Managed,
                mb.GetOrAddString("Run"),
                mb.GetOrAddBlob(sig),
                bodyOffset: rva,
                MetadataTokens.ParameterHandle(1));

            return sysRt;
        }

        private static byte[] PatchCorFlags(byte[] peBytes, CorFlags clearFlags, CorFlags setFlags)
        {
            byte[] copy = (byte[])peBytes.Clone();
            int corHeaderOffset = FindCorHeaderFileOffset(copy);
            uint flags = BitConverter.ToUInt32(copy, corHeaderOffset + 16);
            flags = (flags & ~(uint)clearFlags) | (uint)setFlags;
            Array.Copy(BitConverter.GetBytes(flags), 0, copy, corHeaderOffset + 16, 4);
            return copy;
        }

        private static byte[] PatchCorDirectory(byte[] peBytes, int corRelativeOffset, uint rva, uint size)
        {
            byte[] copy = (byte[])peBytes.Clone();
            int corHeaderOffset = FindCorHeaderFileOffset(copy);
            Array.Copy(BitConverter.GetBytes(rva), 0, copy, corHeaderOffset + corRelativeOffset, 4);
            Array.Copy(BitConverter.GetBytes(size), 0, copy, corHeaderOffset + corRelativeOffset + 4, 4);
            return copy;
        }

        private static int FindCorHeaderFileOffset(byte[] peBytes)
        {
            using var ms = new MemoryStream(peBytes, writable: false);
            using var pe = new PEReader(ms);
            int corRva = pe.PEHeaders.PEHeader!.CorHeaderTableDirectory.RelativeVirtualAddress;
            foreach (SectionHeader sec in pe.PEHeaders.SectionHeaders)
            {
                if (corRva >= sec.VirtualAddress && corRva < sec.VirtualAddress + sec.SizeOfRawData)
                {
                    return sec.PointerToRawData + (corRva - sec.VirtualAddress);
                }
            }
            throw new InvalidOperationException("COR header RVA not mapped to raw section.");
        }

        private static string Sha256Hex(byte[] bytes)
        {
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(bytes);
            var sb = new StringBuilder(64);
            for (int i = 0; i < hash.Length; i++)
            {
                sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }
    }
}
