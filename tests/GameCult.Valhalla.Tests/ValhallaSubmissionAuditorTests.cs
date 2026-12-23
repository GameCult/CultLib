using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using GameCult.Einherjar.Policy;
using GameCult.Valhalla.Host;
using NUnit.Framework;

namespace GameCult.Valhalla.Tests
{
    public interface ITestValhallaBrain
    {
        int Decide(int tick);
    }

    [TestFixture]
    public sealed class ValhallaSubmissionAuditorTests
    {
        private string _tempDir = null!;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "valhalla_audit_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_tempDir))
            {
                try { Directory.Delete(_tempDir, recursive: true); } catch { }
            }
        }

        [Test]
        public void Tier1_PolicyDsl_CompilesDeterministically_WithExactSha256_AndLineColErrors()
        {
            const string dsl = "rule loot:\n  loot_nearest(loot_filter=\"Weapon, AmmoOrEnergy\")\nrule hold:\n  hold()\n";
            byte[] expectedBytes = Encoding.UTF8.GetBytes(dsl);
            string expectedSha = Convert.ToHexString(SHA256.HashData(expectedBytes)).ToLowerInvariant();

            PolicySubmissionResult res = ValhallaSubmissionAuditor.AuditAndCompilePolicyDsl(dsl);
            res.SourceSha256.Should().Be(expectedSha);
            res.Policy.Should().NotBeNull();

            ValhallaSubmissionAuditor.TryCompilePolicyDsl(dsl, out PolicySubmissionResult? res2, out PolicyCompileError okErr)
                .Should().BeTrue(okErr.ToString());
            res2!.SourceSha256.Should().Be(expectedSha);

            const string badDsl = "rule bad:\n  unknown_action_xyz()\n";
            ValhallaSubmissionAuditor.TryCompilePolicyDsl(badDsl, out PolicySubmissionResult? badRes, out PolicyCompileError badErr)
                .Should().BeFalse();
            badRes.Should().BeNull();
            badErr.Line.Should().Be(2);
            badErr.Column.Should().BeGreaterThan(0);

            Action throwBad = () => ValhallaSubmissionAuditor.AuditAndCompilePolicyDsl(badDsl);
            throwBad.Should().Throw<ValhallaAuditViolationException>()
                .Which.Violations[0].Should().Contain("2:");
        }

        [Test]
        public void AuditPolicy_HasZeroHardcodedRustToDustStrings()
        {
            ValhallaAuditPolicy policy = ValhallaAuditPolicy.Default;
            foreach (string s in policy.AllowedAssemblyReferences)
                s.Should().NotContain("RustToDust");
            foreach (string s in policy.AllowedTypeNamespaces)
                s.Should().NotContain("RustToDust");
            foreach (string s in policy.ForbiddenTypesInAllowedNamespaces)
                s.Should().NotContain("RustToDust");
            foreach (string s in policy.ForbiddenTypePrefixes)
                s.Should().NotContain("RustToDust");
        }

        [Test]
        public void Tier2_ValidCompiledDll_LoadsExecutesUnloads_AndCollects()
        {
            string dllPath = Path.Combine(_tempDir, "ValidBrain.dll");
            EmitValidBrainDll(dllPath, "ValidBrain", "CleanBot", 1337);

            ValhallaAuditPolicy policy = CreateTestHostPolicy();
            string expectedSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dllPath))).ToLowerInvariant();

            WeakReference alcRef = LoadRunAndUnload(dllPath, policy, expectedSha, out int decided);
            decided.Should().Be(1337 + 5);

            for (int i = 0; i < 10 && alcRef.IsAlive; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            alcRef.IsAlive.Should().BeFalse("collectible IsolatedBotLoadContext must unload cleanly");
        }

        [Test]
        public void Tier2_RejectsZeroOrMultipleExportedBrainTypes()
        {
            ValhallaAuditPolicy policy = CreateTestHostPolicy();

            // Zero ITestValhallaBrain types
            string zeroPath = Path.Combine(_tempDir, "ZeroBrain.dll");
            EmitEmptyClassDll(zeroPath, "ZeroBrain", "NotABrain");
            Action actZero = () => ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestValhallaBrain>(zeroPath, policy);
            actZero.Should().Throw<ValhallaAuditViolationException>()
                .Which.Message.Should().Contain("zero");

            // Two ITestValhallaBrain types
            string twoPath = Path.Combine(_tempDir, "TwoBrains.dll");
            EmitTwoBrainsDll(twoPath, "TwoBrains");
            Action actTwo = () => ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestValhallaBrain>(twoPath, policy);
            actTwo.Should().Throw<ValhallaAuditViolationException>()
                .Which.Message.Should().Contain("multiple");
        }

        [Test]
        public void Tier2_SecurityProbes_RejectAllForbiddenConstructs()
        {
            // 1. Disallowed assembly reference (System.Net.Http) + disallowed namespace (System.Net.Http)
            string httpDll = Path.Combine(_tempDir, "ProbeHttp.dll");
            EmitMethodCallingDll(httpDll, "ProbeHttp", il =>
            {
                ConstructorInfo? ctor = typeof(System.Net.Http.HttpClient).GetConstructor(Type.EmptyTypes);
                il.Emit(OpCodes.Newobj, ctor!);
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Ret);
            });
            ValhallaSubmissionAuditor.InspectAssembly(httpDll)
                .Should().Contain(v => v.Contains("Disallowed assembly reference") || v.Contains("outside allowlisted namespaces"));

            // 2. Forbidden type in allowed System namespace (System.Environment / System.Activator)
            string envDll = Path.Combine(_tempDir, "ProbeEnv.dll");
            EmitMethodCallingDll(envDll, "ProbeEnv", il =>
            {
                MethodInfo? getVer = typeof(Environment).GetProperty(nameof(Environment.TickCount))!.GetGetMethod()!;
                il.Emit(OpCodes.Call, getVer);
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Ret);
            });
            ValhallaSubmissionAuditor.InspectAssembly(envDll)
                .Should().Contain(v => v.Contains("Forbidden type reference: 'System.Environment'"));

            string actDll = Path.Combine(_tempDir, "ProbeActivator.dll");
            EmitMethodCallingDll(actDll, "ProbeActivator", il =>
            {
                MethodInfo create = typeof(Activator).GetMethod(nameof(Activator.CreateInstance), new[] { typeof(Type) })!;
                il.Emit(OpCodes.Ldtoken, typeof(object));
                il.Emit(OpCodes.Call, typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle))!);
                il.Emit(OpCodes.Call, create);
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Ret);
            });
            ValhallaSubmissionAuditor.InspectAssembly(actDll)
                .Should().Contain(v => v.Contains("Forbidden type reference: 'System.Activator'"));

            // 3. Forbidden System.Type::GetMethod
            string typeReflDll = Path.Combine(_tempDir, "ProbeTypeGetMethod.dll");
            EmitMethodCallingDll(typeReflDll, "ProbeTypeGetMethod", il =>
            {
                MethodInfo gm = typeof(Type).GetMethod(nameof(Type.GetMethod), new[] { typeof(string) })!;
                il.Emit(OpCodes.Ldtoken, typeof(object));
                il.Emit(OpCodes.Call, typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle))!);
                il.Emit(OpCodes.Ldstr, "ToString");
                il.Emit(OpCodes.Callvirt, gm);
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Ret);
            });
            ValhallaSubmissionAuditor.InspectAssembly(typeReflDll)
                .Should().Contain(v => v.Contains("Forbidden System.Type reflection member reference: 'System.Type::GetMethod'"));

            // 4. Forbidden RuntimeHelpers::GetUninitializedObject
            string rhDll = Path.Combine(_tempDir, "ProbeRuntimeHelpers.dll");
            EmitMethodCallingDll(rhDll, "ProbeRuntimeHelpers", il =>
            {
                MethodInfo guo = typeof(RuntimeHelpers).GetMethod(nameof(RuntimeHelpers.GetUninitializedObject), new[] { typeof(Type) })!;
                il.Emit(OpCodes.Ldtoken, typeof(object));
                il.Emit(OpCodes.Call, typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle))!);
                il.Emit(OpCodes.Call, guo);
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Ret);
            });
            ValhallaSubmissionAuditor.InspectAssembly(rhDll)
                .Should().Contain(v => v.Contains("Forbidden RuntimeHelpers member reference: 'System.Runtime.CompilerServices.RuntimeHelpers::GetUninitializedObject'"));

            // 5. Forbidden Delegate::CreateDelegate
            string delDll = Path.Combine(_tempDir, "ProbeDelegate.dll");
            EmitMethodCallingDll(delDll, "ProbeDelegate", il =>
            {
                MethodInfo cd = typeof(Delegate).GetMethod(nameof(Delegate.CreateDelegate), new[] { typeof(Type), typeof(MethodInfo) })!;
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Call, cd);
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Ret);
            });
            ValhallaSubmissionAuditor.InspectAssembly(delDll)
                .Should().Contain(v => v.Contains("Forbidden delegate dynamic-binding member reference: 'System.Delegate::CreateDelegate'"));

            // 6. P/Invoke flag
            string pinvokeDll = Path.Combine(_tempDir, "ProbePInvoke.dll");
            EmitPInvokeDll(pinvokeDll, "ProbePInvoke");
            ValhallaSubmissionAuditor.InspectAssembly(pinvokeDll)
                .Should().Contain(v => v.Contains("P/Invoke") || v.Contains("MethodImport"));

            // 7. Pointer signature
            string ptrDll = Path.Combine(_tempDir, "ProbePointer.dll");
            EmitPointerMethodDll(ptrDll, "ProbePointer");
            ValhallaSubmissionAuditor.InspectAssembly(ptrDll)
                .Should().Contain(v => v.Contains("pointer/function-pointer signature"));

            // 8. Forbidden IL opcodes: localloc, calli, cpblk
            string locallocDll = Path.Combine(_tempDir, "ProbeLocalloc.dll");
            EmitMethodCallingDll(locallocDll, "ProbeLocalloc", il =>
            {
                il.Emit(OpCodes.Ldc_I4_4);
                il.Emit(OpCodes.Localloc);
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Ret);
            });
            ValhallaSubmissionAuditor.InspectAssembly(locallocDll)
                .Should().Contain(v => v.Contains("localloc"));

            string cpblkDll = Path.Combine(_tempDir, "ProbeCpblk.dll");
            EmitMethodCallingDll(cpblkDll, "ProbeCpblk", il =>
            {
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Conv_U);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Conv_U);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Cpblk);
                il.Emit(OpCodes.Ret);
            });
            ValhallaSubmissionAuditor.InspectAssembly(cpblkDll)
                .Should().Contain(v => v.Contains("cpblk"));

            string calliDll = Path.Combine(_tempDir, "ProbeCalli.dll");
            EmitRawCalliAssembly(calliDll);
            ValhallaSubmissionAuditor.InspectAssembly(calliDll)
                .Should().Contain(v => v.Contains("calli"));

            // 9. Path-traversal sibling ref & missing sibling DLL
            byte[] traversalPe = BuildMinimalPeWithAssemblyRef("../evil");
            ValhallaSubmissionAuditor.InspectAssemblyBytes(traversalPe, "Traversal.dll", siblingBaseDir: _tempDir)
                .Should().Contain(v => v.Contains("invalid path characters"));

            byte[] missingSiblingPe = BuildMinimalPeWithAssemblyRef("MissingSiblingDep");
            ValhallaSubmissionAuditor.InspectAssemblyBytes(missingSiblingPe, "Missing.dll", siblingBaseDir: _tempDir)
                .Should().Contain(v => v.Contains("Disallowed assembly reference outside allowlist: 'MissingSiblingDep'"));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference LoadRunAndUnload(
            string dllPath,
            ValhallaAuditPolicy policy,
            string expectedSha,
            out int decided)
        {
            using IsolatedSubmissionHandle handle = ValhallaSubmissionAuditor.LoadIsolatedBrain<ITestValhallaBrain>(dllPath, policy);
            handle.SourceSha256.Should().Be(expectedSha);
            ITestValhallaBrain brain = handle.CreateInstance<ITestValhallaBrain>();
            decided = brain.Decide(5);
            return handle.LoadContextWeakReference;
        }

        private static ValhallaAuditPolicy CreateTestHostPolicy()
        {
            Assembly hostAsm = typeof(ITestValhallaBrain).Assembly;
            string hostAsmName = hostAsm.GetName().Name!;
            return new ValhallaAuditPolicy(
                extraAllowedAssemblies: new[] { hostAsmName },
                extraAllowedNamespaces: new[] { typeof(ITestValhallaBrain).Namespace! },
                hostAssemblyBindings: new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase)
                {
                    [hostAsmName] = hostAsm
                });
        }

        private static void EmitValidBrainDll(string path, string asmName, string typeName, int bias)
        {
            var ab = new PersistedAssemblyBuilder(new AssemblyName(asmName), typeof(object).Assembly);
            ModuleBuilder mb = ab.DefineDynamicModule(asmName + ".dll");
            TypeBuilder tb = mb.DefineType(
                "TestBots." + typeName,
                TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed,
                typeof(object),
                new[] { typeof(ITestValhallaBrain) });

            ConstructorBuilder ctor = tb.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes);
            ILGenerator ctorIl = ctor.GetILGenerator();
            ctorIl.Emit(OpCodes.Ldarg_0);
            ctorIl.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
            ctorIl.Emit(OpCodes.Ret);

            MethodBuilder decide = tb.DefineMethod(
                nameof(ITestValhallaBrain.Decide),
                MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot,
                typeof(int),
                new[] { typeof(int) });
            ILGenerator il = decide.GetILGenerator();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4, bias);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ret);

            tb.DefineMethodOverride(decide, typeof(ITestValhallaBrain).GetMethod(nameof(ITestValhallaBrain.Decide))!);
            tb.CreateType();
            ab.Save(path);
        }

        private static void EmitEmptyClassDll(string path, string asmName, string typeName)
        {
            var ab = new PersistedAssemblyBuilder(new AssemblyName(asmName), typeof(object).Assembly);
            ModuleBuilder mb = ab.DefineDynamicModule(asmName + ".dll");
            TypeBuilder tb = mb.DefineType("TestBots." + typeName, TypeAttributes.Public | TypeAttributes.Class);
            tb.CreateType();
            ab.Save(path);
        }

        private static void EmitTwoBrainsDll(string path, string asmName)
        {
            var ab = new PersistedAssemblyBuilder(new AssemblyName(asmName), typeof(object).Assembly);
            ModuleBuilder mb = ab.DefineDynamicModule(asmName + ".dll");
            foreach (string name in new[] { "BrainOne", "BrainTwo" })
            {
                TypeBuilder tb = mb.DefineType(
                    "TestBots." + name,
                    TypeAttributes.Public | TypeAttributes.Class,
                    typeof(object),
                    new[] { typeof(ITestValhallaBrain) });
                ConstructorBuilder ctor = tb.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes);
                ILGenerator ctorIl = ctor.GetILGenerator();
                ctorIl.Emit(OpCodes.Ldarg_0);
                ctorIl.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
                ctorIl.Emit(OpCodes.Ret);

                MethodBuilder decide = tb.DefineMethod(
                    nameof(ITestValhallaBrain.Decide),
                    MethodAttributes.Public | MethodAttributes.Virtual,
                    typeof(int),
                    new[] { typeof(int) });
                ILGenerator il = decide.GetILGenerator();
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ret);
                tb.DefineMethodOverride(decide, typeof(ITestValhallaBrain).GetMethod(nameof(ITestValhallaBrain.Decide))!);
                tb.CreateType();
            }
            ab.Save(path);
        }

        private static void EmitMethodCallingDll(string path, string asmName, Action<ILGenerator> emitBody)
        {
            var ab = new PersistedAssemblyBuilder(new AssemblyName(asmName), typeof(object).Assembly);
            ModuleBuilder mb = ab.DefineDynamicModule(asmName + ".dll");
            TypeBuilder tb = mb.DefineType("Probes.ProbeType", TypeAttributes.Public | TypeAttributes.Class);
            MethodBuilder m = tb.DefineMethod("Run", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
            emitBody(m.GetILGenerator());
            tb.CreateType();
            ab.Save(path);
        }

        private static void EmitPInvokeDll(string path, string asmName)
        {
            var ab = new PersistedAssemblyBuilder(new AssemblyName(asmName), typeof(object).Assembly);
            ModuleBuilder mb = ab.DefineDynamicModule(asmName + ".dll");
            TypeBuilder tb = mb.DefineType("Probes.NativeProbe", TypeAttributes.Public | TypeAttributes.Class);
            tb.DefinePInvokeMethod(
                "GetTickCount",
                "kernel32.dll",
                MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.PinvokeImpl,
                CallingConventions.Standard,
                typeof(uint),
                Type.EmptyTypes,
                System.Runtime.InteropServices.CallingConvention.Winapi,
                System.Runtime.InteropServices.CharSet.Auto);
            tb.CreateType();
            ab.Save(path);
        }

        private static void EmitPointerMethodDll(string path, string asmName)
        {
            var ab = new PersistedAssemblyBuilder(new AssemblyName(asmName), typeof(object).Assembly);
            ModuleBuilder mb = ab.DefineDynamicModule(asmName + ".dll");
            TypeBuilder tb = mb.DefineType("Probes.PtrProbe", TypeAttributes.Public | TypeAttributes.Class);
            MethodBuilder m = tb.DefineMethod("TakePtr", MethodAttributes.Public | MethodAttributes.Static, typeof(void), new[] { typeof(int*) });
            ILGenerator il = m.GetILGenerator();
            il.Emit(OpCodes.Ret);
            tb.CreateType();
            ab.Save(path);
        }

        private static void EmitRawCalliAssembly(string path)
        {
            var metadata = new MetadataBuilder();
            var ilStream = new BlobBuilder();
            var methodEncoder = new InstructionEncoder(ilStream);

            var sigBlob = new BlobBuilder();
            new BlobEncoder(sigBlob).MethodSignature().Parameters(0, rt => rt.Void(), _ => { });
            StandaloneSignatureHandle calliSig = metadata.AddStandaloneSignature(metadata.GetOrAddBlob(sigBlob));

            methodEncoder.OpCode(ILOpCode.Ldc_i4_0);
            methodEncoder.OpCode(ILOpCode.Conv_u);
            methodEncoder.OpCode(ILOpCode.Calli);
            methodEncoder.Token(MetadataTokens.GetToken(calliSig));
            methodEncoder.OpCode(ILOpCode.Ret);

            var methodBodyStream = new MethodBodyStreamEncoder(ilStream);
            int bodyOffset = methodBodyStream.AddMethodBody(methodEncoder);

            metadata.AddModule(0, metadata.GetOrAddString("ProbeCalli.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
            metadata.AddAssembly(metadata.GetOrAddString("ProbeCalli"), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.Sha256);

            var voidSig = new BlobBuilder();
            new BlobEncoder(voidSig).MethodSignature().Parameters(0, rt => rt.Void(), _ => { });
            MethodDefinitionHandle mdef = metadata.AddMethodDefinition(
                MethodAttributes.Public | MethodAttributes.Static,
                MethodImplAttributes.IL,
                metadata.GetOrAddString("CallIt"),
                metadata.GetOrAddBlob(voidSig),
                bodyOffset,
                default);

            metadata.AddTypeDefinition(
                TypeAttributes.Public | TypeAttributes.Class,
                metadata.GetOrAddString("Probes"),
                metadata.GetOrAddString("CalliProbe"),
                default,
                MetadataTokens.FieldDefinitionHandle(1),
                mdef);

            var peHeader = new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll);
            var peBuilder = new ManagedPEBuilder(peHeader, new MetadataRootBuilder(metadata), ilStream);
            var peBlob = new BlobBuilder();
            peBuilder.Serialize(peBlob);
            File.WriteAllBytes(path, peBlob.ToArray());
        }

        private static byte[] BuildMinimalPeWithAssemblyRef(string refName)
        {
            var metadata = new MetadataBuilder();
            metadata.AddModule(0, metadata.GetOrAddString("ProbeRef.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
            metadata.AddAssembly(metadata.GetOrAddString("ProbeRef"), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.Sha256);
            metadata.AddAssemblyReference(
                metadata.GetOrAddString(refName),
                new Version(1, 0, 0, 0),
                default,
                default,
                0,
                default);
            metadata.AddTypeDefinition(
                TypeAttributes.Public | TypeAttributes.Class,
                metadata.GetOrAddString("Probes"),
                metadata.GetOrAddString("RefProbe"),
                default,
                MetadataTokens.FieldDefinitionHandle(1),
                MetadataTokens.MethodDefinitionHandle(1));

            var peHeader = new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll);
            var peBuilder = new ManagedPEBuilder(peHeader, new MetadataRootBuilder(metadata), new BlobBuilder());
            var peBlob = new BlobBuilder();
            peBuilder.Serialize(peBlob);
            return peBlob.ToArray();
        }
    }
}
