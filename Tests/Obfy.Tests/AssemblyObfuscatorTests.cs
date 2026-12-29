using System.Runtime.InteropServices;
using System.Runtime.Loader;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Microsoft.Extensions.Logging;
using Moq;
using Obfy.Core.Models;
using Obfy.Core.Obfuscators;
using Obfy.Core.Obfuscators.Assembly;
using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;
using Shouldly;

namespace Obfy.Tests;

/// <summary>
/// Tests for assembly-based obfuscators using dnlib.
/// </summary>
public class AssemblyObfuscatorTests
{
    #region Test Helpers

    private static ModuleDef CreateTestModule()
    {
        var module = new ModuleDefUser("TestAssembly", Guid.NewGuid(), AssemblyRefUser.CreateMscorlibReferenceCLR40());
        var assembly = new AssemblyDefUser("TestAssembly", new Version(1, 0, 0, 0));
        assembly.Modules.Add(module);
        return module;
    }

    private static bool IsInjectedJunkType(TypeDef type) =>
        !type.IsGlobalModuleType &&
        type.Name != AntiDecompilerObfuscator.ConfusedByAttributeName &&
        type.Name != AntiDecompilerObfuscator.DotfuscatorAttributeName &&
        type.Name != WatermarkObfuscator.AttributeTypeName;

    private static TypeDef CreateTestType(ModuleDef module, string name, bool isPublic = false)
    {
        var attrs = isPublic ? TypeAttributes.Public : TypeAttributes.NotPublic;
        attrs |= TypeAttributes.Class;

        var typeDef = new TypeDefUser("TestNamespace", name, module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = attrs
        };
        module.Types.Add(typeDef);
        return typeDef;
    }

    private static MethodDef CreateTestMethod(TypeDef type, string name, bool isPublic = false)
    {
        var attrs = isPublic ? MethodAttributes.Public : MethodAttributes.Private;
        attrs |= MethodAttributes.Static;

        var method = new MethodDefUser(
            name,
            MethodSig.CreateStatic(type.Module.CorLibTypes.Void),
            MethodImplAttributes.IL,
            attrs);

        var body = new CilBody();
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        method.Body = body;

        type.Methods.Add(method);
        return method;
    }

    private static MethodDef CreateMethodWithString(TypeDef type, string name, string stringValue)
    {
        var method = new MethodDefUser(
            name,
            MethodSig.CreateStatic(type.Module.CorLibTypes.String),
            MethodImplAttributes.IL,
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody();
        body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, stringValue));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        method.Body = body;

        type.Methods.Add(method);
        return method;
    }

    private static MethodDef CreateMethodWithStringAndExceptionHandler(TypeDef type, string name, string stringValue)
    {
        var method = new MethodDefUser(
            name,
            MethodSig.CreateStatic(type.Module.CorLibTypes.String),
            MethodImplAttributes.IL,
            MethodAttributes.Private | MethodAttributes.Static);

        var ldstr = Instruction.Create(OpCodes.Ldstr, stringValue);
        var ret = Instruction.Create(OpCodes.Ret);
        var catchPop = Instruction.Create(OpCodes.Pop);
        var leaveTry = Instruction.Create(OpCodes.Leave, ret);
        var leaveCatch = Instruction.Create(OpCodes.Leave, ret);
        var ldnull = Instruction.Create(OpCodes.Ldnull);

        var body = new CilBody();
        body.Instructions.Add(ldstr);
        body.Instructions.Add(leaveTry);
        body.Instructions.Add(catchPop);
        body.Instructions.Add(ldnull);
        body.Instructions.Add(leaveCatch);
        body.Instructions.Add(ret);
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            TryStart = ldstr,
            TryEnd = catchPop,
            HandlerStart = catchPop,
            HandlerEnd = ret,
            CatchType = type.Module.CorLibTypes.Object.ToTypeDefOrRef()
        });
        method.Body = body;
        type.Methods.Add(method);
        return method;
    }

    private static MethodDef CreateMethodWithMultipleInstructions(TypeDef type, string name, int instructionCount)
    {
        var method = new MethodDefUser(
            name,
            MethodSig.CreateStatic(type.Module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody();

        // Add local variable
        var local = new Local(type.Module.CorLibTypes.Int32);
        body.Variables.Add(local);

        // Initialize local
        body.Instructions.Add(Instruction.CreateLdcI4(0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, local));

        // Add multiple instructions
        for (int i = 0; i < instructionCount - 4; i++)
        {
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, local));
            body.Instructions.Add(Instruction.CreateLdcI4(1));
            body.Instructions.Add(Instruction.Create(OpCodes.Add));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, local));
        }

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, local));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        body.UpdateInstructionOffsets();
        method.Body = body;

        type.Methods.Add(method);
        return method;
    }

    private static FieldDef CreateTestField(TypeDef type, string name, bool isPublic = false)
    {
        var attrs = isPublic ? FieldAttributes.Public : FieldAttributes.Private;
        var field = new FieldDefUser(name, new FieldSig(type.Module.CorLibTypes.String), attrs);
        type.Fields.Add(field);
        return field;
    }

    private static PropertyDef CreateTestProperty(TypeDef type, string name, bool isPublic = false)
    {
        var attrs = isPublic ? MethodAttributes.Public : MethodAttributes.Private;
        attrs |= MethodAttributes.SpecialName | MethodAttributes.HideBySig;

        // Create backing field
        var backingField = new FieldDefUser(
            $"<{name}>k__BackingField",
            new FieldSig(type.Module.CorLibTypes.String),
            FieldAttributes.Private);
        type.Fields.Add(backingField);

        // Create getter
        var getter = new MethodDefUser(
            $"get_{name}",
            MethodSig.CreateInstance(type.Module.CorLibTypes.String),
            MethodImplAttributes.IL,
            attrs);

        var getterBody = new CilBody();
        getterBody.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        getterBody.Instructions.Add(Instruction.Create(OpCodes.Ldfld, backingField));
        getterBody.Instructions.Add(Instruction.Create(OpCodes.Ret));
        getter.Body = getterBody;
        type.Methods.Add(getter);

        // Create property
        var property = new PropertyDefUser(name, new PropertySig(true, type.Module.CorLibTypes.String));
        property.GetMethod = getter;
        type.Properties.Add(property);

        return property;
    }

    private static bool TickDeltaKillsProcess(MethodDef check)
    {
        var instructions = check.Body.Instructions;
        for (var i = 0; i < instructions.Count - 1; i++)
        {
            if (!instructions[i].IsLdcI4() || instructions[i].GetLdcI4Value() != 1000)
                continue;

            var next = instructions[i + 1].OpCode;
            if (next == OpCodes.Ble || next == OpCodes.Ble_S ||
                next == OpCodes.Bgt || next == OpCodes.Bgt_S ||
                next == OpCodes.Bge || next == OpCodes.Bge_S ||
                next == OpCodes.Blt || next == OpCodes.Blt_S ||
                next == OpCodes.Beq || next == OpCodes.Bne_Un)
                return true;
        }

        return false;
    }

    #endregion

    #region StringEncryptionObfuscator Tests

    [Fact]
    public async Task StringEncryption_EncryptsStringLiterals()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        var method = CreateMethodWithString(type, "GetMessage", "Hello World - Secret Message");

        var logger = new Mock<ILogger<StringEncryptionObfuscator>>();
        var obfuscator = new StringEncryptionObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            StringEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Aes256, MinStringLength = 5 }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        result.Statistics.StringsEncrypted.ShouldBeGreaterThan(0);

        // Verify original string is no longer in method body as ldstr
        var hasOriginalString = method.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Ldstr && (string)i.Operand == "Hello World - Secret Message");
        hasOriginalString.ShouldBeFalse();
    }

    [Theory]
    [InlineData(EncryptionAlgorithm.Xor)]
    [InlineData(EncryptionAlgorithm.Aes256)]
    public async Task StringEncryption_RuntimeDecryptsOriginalString(EncryptionAlgorithm algorithm)
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Greeter", isPublic: true);
        var method = CreateMethodWithString(type, "GetMessage", "HelloWorldSecret");
        method.Attributes = MethodAttributes.Public | MethodAttributes.Static;

        var logger = new Mock<ILogger<StringEncryptionObfuscator>>();
        var obfuscator = new StringEncryptionObfuscator(logger.Object);
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = true, Algorithm = algorithm, MinStringLength = 3 }
        };
        var context = PipelineContext.ForAssembly(module, settings);
        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();

        var dir = Path.Combine(Path.GetTempPath(), $"obfy-str-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "TestAssembly.dll");
        try
        {
            module.Write(path);
            var alc = new AssemblyLoadContext($"rt-{Guid.NewGuid():N}", isCollectible: true);
            try
            {
                var asm = alc.LoadFromAssemblyPath(path);
                var greeter = asm.GetType("TestNamespace.Greeter");
                greeter.ShouldNotBeNull();
                var getMessage = greeter!.GetMethod("GetMessage");
                getMessage.ShouldNotBeNull();
                var value = (string)getMessage!.Invoke(null, null)!;
                value.ShouldBe("HelloWorldSecret");
            }
            finally
            {
                alc.Unload();
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    [Theory]
    [InlineData(EncryptionAlgorithm.Xor)]
    [InlineData(EncryptionAlgorithm.Aes256)]
    public async Task StringEncryption_StoresBlobsInOneRva_AndStillDecrypts(EncryptionAlgorithm algorithm)
    {
        var longText = new string('x', 400);
        const string accented = "héllo—secret";
        var module = CreateTestModule();
        var type = CreateTestType(module, "Greeter", isPublic: true);
        var longMethod = CreateMethodWithString(type, "GetLong", longText);
        var accentedMethod = CreateMethodWithString(type, "GetAccented", accented);
        longMethod.Attributes = MethodAttributes.Public | MethodAttributes.Static;
        accentedMethod.Attributes = MethodAttributes.Public | MethodAttributes.Static;

        var obfuscator = new StringEncryptionObfuscator(new Mock<ILogger<StringEncryptionObfuscator>>().Object);
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            StringEncryption = { Enabled = true, Algorithm = algorithm, MinStringLength = 3 }
        };
        var result = await obfuscator.ObfuscateAsync(PipelineContext.ForAssembly(module, settings));
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Statistics.StringsEncrypted.ShouldBe(2);

        var decryptor = module.Types.First(t => t.Namespace == "Obfy.Runtime" && t.Name == "<StringDecryptor>");
        var cctor = decryptor.FindStaticConstructor();
        cctor.ShouldNotBeNull();
        // The 32-byte key is still stored one byte at a time. The ciphertext blobs are not.
        cctor!.Body.Instructions.Count(i => i.OpCode == OpCodes.Stelem_I1).ShouldBe(32);
        cctor.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Call && ((IMethod)i.Operand).Name == "InitializeArray");
        var rva = decryptor.Fields.Single(f => f.HasFieldRVA);
        rva.InitialValue.Length.ShouldBeGreaterThan(400);

        var dir = Path.Combine(Path.GetTempPath(), $"obfy-str-rva-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "TestAssembly.dll");
        try
        {
            module.Write(path);
            var alc = new AssemblyLoadContext($"rva-{Guid.NewGuid():N}", isCollectible: true);
            try
            {
                var asm = alc.LoadFromAssemblyPath(path);
                var greeter = asm.GetType("TestNamespace.Greeter");
                greeter.ShouldNotBeNull();
                greeter!.GetMethod("GetLong")!.Invoke(null, null).ShouldBe(longText);
                greeter.GetMethod("GetAccented")!.Invoke(null, null).ShouldBe(accented);
            }
            finally
            {
                alc.Unload();
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task StringEncryption_SkipsShortStrings()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        var method = CreateMethodWithString(type, "GetShort", "Hi"); // 2 chars, below threshold

        var logger = new Mock<ILogger<StringEncryptionObfuscator>>();
        var obfuscator = new StringEncryptionObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            StringEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Aes256, MinStringLength = 5 }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        result.Statistics.StringsEncrypted.ShouldBe(0);

        // Verify short string is still present
        var hasShortString = method.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Ldstr && (string)i.Operand == "Hi");
        hasShortString.ShouldBeTrue();
    }

    [Fact]
    public async Task StringEncryption_EncryptsExceptionHandlerMethods()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        var handled = CreateMethodWithStringAndExceptionHandler(type, "Handled", "ALongEnoughString");
        var sibling = CreateMethodWithString(type, "Plain", "AnotherLongString");

        var obfuscator = new StringEncryptionObfuscator(new Mock<ILogger<StringEncryptionObfuscator>>().Object);
        var settings = new ObfySettings
        {
            StringEncryption = { Enabled = true, MinStringLength = 3 }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.StringsEncrypted.ShouldBeGreaterThanOrEqualTo(2);

        handled.Body.Instructions.ShouldNotContain(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand! == "ALongEnoughString");
        sibling.Body.Instructions.ShouldNotContain(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand! == "AnotherLongString");
        handled.Body.HasExceptionHandlers.ShouldBeTrue();
    }

    [Fact]
    public async Task StringEncryption_InjectsDecryptorType()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        CreateMethodWithString(type, "GetMessage", "This is a long secret message");

        var logger = new Mock<ILogger<StringEncryptionObfuscator>>();
        var obfuscator = new StringEncryptionObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            StringEncryption = { Enabled = true, MinStringLength = 5 }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        await obfuscator.ObfuscateAsync(context);

        // Assert
        var decryptorType = module.Types.FirstOrDefault(t => t.Namespace == "Obfy.Runtime");
        decryptorType.ShouldNotBeNull();
        decryptorType.FindMethod("Decrypt").ShouldNotBeNull();
    }

    [Fact]
    public async Task StringEncryption_XorAlgorithm_EncryptsStrings()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        CreateMethodWithString(type, "GetMessage", "XOR encrypted message here");

        var logger = new Mock<ILogger<StringEncryptionObfuscator>>();
        var obfuscator = new StringEncryptionObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            StringEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Xor, MinStringLength = 5 }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        result.Statistics.StringsEncrypted.ShouldBeGreaterThan(0);
    }

    [Fact]
    public void StringEncryption_Properties_AreCorrect()
    {
        var logger = new Mock<ILogger<StringEncryptionObfuscator>>();
        var obfuscator = new StringEncryptionObfuscator(logger.Object);

        obfuscator.Name.ShouldBe("StringEncryption");
        obfuscator.Priority.ShouldBe(10);
        obfuscator.SupportsTargetType(TargetType.Assembly).ShouldBeTrue();
        obfuscator.SupportsTargetType(TargetType.SourceCode).ShouldBeFalse();
    }

    [Fact]
    public void StringEncryption_IsEnabled_RespectsSettings()
    {
        var logger = new Mock<ILogger<StringEncryptionObfuscator>>();
        var obfuscator = new StringEncryptionObfuscator(logger.Object);

        var enabledSettings = new ObfySettings { StringEncryption = { Enabled = true } };
        var disabledSettings = new ObfySettings { StringEncryption = { Enabled = false } };

        obfuscator.IsEnabled(enabledSettings).ShouldBeTrue();
        obfuscator.IsEnabled(disabledSettings).ShouldBeFalse();
    }

    #endregion

    #region SymbolRenamingObfuscator Tests

    [Fact]
    public async Task SymbolRenaming_RenamesPrivateTypes()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "PrivateTestClass", isPublic: false);
        CreateTestMethod(type, "TestMethod");

        var logger = new Mock<ILogger<SymbolRenamingObfuscator>>();
        var nameGenerator = new NameGenerator();
        var obfuscator = new SymbolRenamingObfuscator(nameGenerator, logger.Object);

        var settings = new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameTypes = true, Mode = NamingMode.Sequential }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        result.Statistics.TypesRenamed.ShouldBeGreaterThan(0);
        type.Name.String.ShouldNotBe("PrivateTestClass");
    }

    [Fact]
    public async Task SymbolRenaming_PreservesPublicApi()
    {
        // Arrange
        var module = CreateTestModule();
        var publicType = CreateTestType(module, "PublicClass", isPublic: true);
        CreateTestMethod(publicType, "PublicMethod", isPublic: true);

        var logger = new Mock<ILogger<SymbolRenamingObfuscator>>();
        var nameGenerator = new NameGenerator();
        var obfuscator = new SymbolRenamingObfuscator(nameGenerator, logger.Object);

        var settings = new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameTypes = true, PreservePublicApi = true }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        await obfuscator.ObfuscateAsync(context);

        // Assert
        publicType.Name.String.ShouldBe("PublicClass");
    }

    [Fact]
    public async Task SymbolRenaming_RenameParameters_HonorsPreservePublicApi()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Calc", isPublic: true);

        var publicMethod = new MethodDefUser(
            "Add",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.Int32, module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        publicMethod.ParamDefs.Add(new ParamDefUser("left", 1));
        publicMethod.ParamDefs.Add(new ParamDefUser("right", 2));
        var publicBody = new CilBody();
        publicBody.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        publicBody.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        publicBody.Instructions.Add(Instruction.Create(OpCodes.Add));
        publicBody.Instructions.Add(Instruction.Create(OpCodes.Ret));
        publicMethod.Body = publicBody;
        type.Methods.Add(publicMethod);

        var privateMethod = new MethodDefUser(
            "Hidden",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Private | MethodAttributes.Static);
        privateMethod.ParamDefs.Add(new ParamDefUser("secret", 1));
        var privateBody = new CilBody();
        privateBody.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        privateBody.Instructions.Add(Instruction.Create(OpCodes.Ret));
        privateMethod.Body = privateBody;
        type.Methods.Add(privateMethod);

        var obfuscator = new SymbolRenamingObfuscator(
            new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);
        var settings = new ObfySettings
        {
            SymbolRenaming =
            {
                Enabled = true,
                RenameMethods = true,
                RenameParameters = true,
                PreservePublicApi = true,
                Mode = NamingMode.Sequential
            }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.ParametersRenamed.ShouldBeGreaterThan(0);

        publicMethod.ParamDefs.ShouldContain(p => p.Name == "left");
        publicMethod.ParamDefs.ShouldContain(p => p.Name == "right");
        privateMethod.ParamDefs.ShouldNotContain(p => p.Name == "secret");
    }

    [Fact]
    public async Task SymbolRenaming_RenamesMethods()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        var method = CreateTestMethod(type, "PrivateMethod", isPublic: false);

        var logger = new Mock<ILogger<SymbolRenamingObfuscator>>();
        var nameGenerator = new NameGenerator();
        var obfuscator = new SymbolRenamingObfuscator(nameGenerator, logger.Object);

        var settings = new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameMethods = true, Mode = NamingMode.Sequential }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        result.Statistics.MethodsRenamed.ShouldBeGreaterThan(0);
        method.Name.String.ShouldNotBe("PrivateMethod");
    }

    [Fact]
    public async Task SymbolRenaming_RenamesFields()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        var field = CreateTestField(type, "privateField", isPublic: false);

        var logger = new Mock<ILogger<SymbolRenamingObfuscator>>();
        var nameGenerator = new NameGenerator();
        var obfuscator = new SymbolRenamingObfuscator(nameGenerator, logger.Object);

        var settings = new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameFields = true, Mode = NamingMode.Sequential }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        result.Statistics.FieldsRenamed.ShouldBeGreaterThan(0);
        field.Name.String.ShouldNotBe("privateField");
    }

    [Fact]
    public async Task SymbolRenaming_RenamesProperties()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        var property = CreateTestProperty(type, "PrivateProperty", isPublic: false);

        var logger = new Mock<ILogger<SymbolRenamingObfuscator>>();
        var nameGenerator = new NameGenerator();
        var obfuscator = new SymbolRenamingObfuscator(nameGenerator, logger.Object);

        var settings = new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameProperties = true, Mode = NamingMode.Sequential }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        result.Statistics.PropertiesRenamed.ShouldBeGreaterThan(0);
        property.Name.String.ShouldNotBe("PrivateProperty");
    }

    [Fact]
    public async Task SymbolRenaming_GeneratesSymbolMap()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "MappedClass", isPublic: false);

        var logger = new Mock<ILogger<SymbolRenamingObfuscator>>();
        var nameGenerator = new NameGenerator();
        var obfuscator = new SymbolRenamingObfuscator(nameGenerator, logger.Object);

        var settings = new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameTypes = true }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        await obfuscator.ObfuscateAsync(context);

        // Assert
        context.SymbolMap.ShouldNotBeEmpty();
        context.SymbolMap.Keys.ShouldContain(k => k.StartsWith("Type:"));
    }

    [Fact]
    public void SymbolRenaming_Properties_AreCorrect()
    {
        var logger = new Mock<ILogger<SymbolRenamingObfuscator>>();
        var nameGenerator = new NameGenerator();
        var obfuscator = new SymbolRenamingObfuscator(nameGenerator, logger.Object);

        obfuscator.Name.ShouldBe("SymbolRenaming");
        obfuscator.Priority.ShouldBe(50);
        obfuscator.SupportsTargetType(TargetType.Assembly).ShouldBeTrue();
        obfuscator.SupportsTargetType(TargetType.SourceCode).ShouldBeFalse();
    }

    [Fact]
    public async Task SymbolRenaming_RenamesObfyCoreModelsNamespaceInTargetAssembly()
    {
        var module = CreateTestModule();
        var typeDef = new TypeDefUser(
            "Obfy.Core.Models",
            "ObfySettings",
            module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Class
        };
        module.Types.Add(typeDef);

        var obfuscator = new SymbolRenamingObfuscator(new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameTypes = true, RenameNamespaces = true, Mode = NamingMode.Sequential }
        });

        await obfuscator.ObfuscateAsync(context);

        typeDef.Name.String.ShouldNotBe("ObfySettings");
        typeDef.Namespace.String.ShouldNotBe("Obfy.Core.Models");
    }

    #endregion

    #region ControlFlowObfuscator Tests

    private static void AddLinearIntMethod(TypeDef type, string name)
    {
        // public static int M() { int x = 7; x = x + 35; x = x * 3; return x; } => 126
        // Straight-line, stack-neutral at every statement boundary — the shape Switch flattening targets.
        var method = new MethodDefUser(
            name,
            MethodSig.CreateStatic(type.Module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        var x = new Local(type.Module.CorLibTypes.Int32);
        body.Variables.Add(x);

        body.Instructions.Add(Instruction.CreateLdcI4(7));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, x));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, x));
        body.Instructions.Add(Instruction.CreateLdcI4(35));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, x));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, x));
        body.Instructions.Add(Instruction.CreateLdcI4(3));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, x));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, x));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        method.Body = body;
        type.Methods.Add(method);
    }

    private static void AddDeepStackSumMethod(TypeDef type, string name, int blocks)
    {
        // public static int M() { int total = 0; <blocks> times: total += 1+2+3+4+5+6; return total; }
        // Each block pushes six operands before its first add, so the evaluation stack is exactly six
        // deep at one insertion point per block. maxstack is declared the way a C# compiler would:
        // the real maximum, six.
        var method = new MethodDefUser(
            name,
            MethodSig.CreateStatic(type.Module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true, MaxStack = 6 };
        var total = new Local(type.Module.CorLibTypes.Int32);
        body.Variables.Add(total);

        for (var b = 0; b < blocks; b++)
        {
            for (var v = 1; v <= 6; v++)
                body.Instructions.Add(Instruction.CreateLdcI4(v));
            for (var a = 0; a < 5; a++)
                body.Instructions.Add(Instruction.Create(OpCodes.Add));
            body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, total));
            body.Instructions.Add(Instruction.Create(OpCodes.Add));
            body.Instructions.Add(Instruction.Create(OpCodes.Stloc, total));
        }

        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, total));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        method.Body = body;
        type.Methods.Add(method);
    }

    [Fact]
    public async Task ControlFlow_SwitchMode_ProducesRunnableAssembly()
    {
        // Switch flattening previously chunked IL every 4 instructions regardless of stack depth,
        // producing unverifiable IL (InvalidProgramException at JIT). This runs the flattened method.
        var module = CreateTestModule();
        var type = CreateTestType(module, "Machine", isPublic: true);
        AddLinearIntMethod(type, "Compute");

        var logger = new Mock<ILogger<ControlFlowObfuscator>>();
        var obfuscator = new ControlFlowObfuscator(logger.Object);
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Switch, Intensity = 100 }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.MethodsControlFlowObfuscated.ShouldBe(1);

        var dir = Path.Combine(Path.GetTempPath(), $"obfy-cf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "TestAssembly.dll");
        try
        {
            module.Write(path);
            var alc = new AssemblyLoadContext($"rt-{Guid.NewGuid():N}", isCollectible: true);
            try
            {
                var asm = alc.LoadFromAssemblyPath(path);
                var machine = asm.GetType("TestNamespace.Machine");
                machine.ShouldNotBeNull();
                ((int)machine!.GetMethod("Compute")!.Invoke(null, null)!).ShouldBe(126);
            }
            finally
            {
                alc.Unload();
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task ControlFlow_ObfuscatesMethodsWithSufficientInstructions()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        CreateMethodWithMultipleInstructions(type, "LongMethod", 20);

        var logger = new Mock<ILogger<ControlFlowObfuscator>>();
        var obfuscator = new ControlFlowObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.OpaquePredicate, Intensity = 100 }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        result.Statistics.MethodsControlFlowObfuscated.ShouldBe(1);
        type.FindMethod("LongMethod")!.Body.Instructions.Count.ShouldBeGreaterThan(20);
    }

    [Fact]
    public async Task ControlFlow_SkipsMethodsWithTooFewInstructions()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        var method = CreateTestMethod(type, "ShortMethod"); // Only has ret instruction

        var logger = new Mock<ILogger<ControlFlowObfuscator>>();
        var obfuscator = new ControlFlowObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Switch, Intensity = 100 }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        var originalInstructionCount = method.Body.Instructions.Count;

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        method.Body.Instructions.Count.ShouldBe(originalInstructionCount);
    }

    [Fact]
    public async Task ControlFlow_RecordsExceptionHandlerSkip()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        var method = CreateMethodWithMultipleInstructions(type, "Handled", 20);
        var tryStart = method.Body.Instructions[0];
        var handlerEnd = method.Body.Instructions[^1];
        method.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            TryStart = tryStart,
            TryEnd = handlerEnd,
            HandlerStart = handlerEnd,
            HandlerEnd = handlerEnd,
            CatchType = module.CorLibTypes.Object.ToTypeDefOrRef()
        });

        var obfuscator = new ControlFlowObfuscator(new Mock<ILogger<ControlFlowObfuscator>>().Object);
        var settings = new ObfySettings
        {
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Switch, Intensity = 100 }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.MethodsControlFlowObfuscated.ShouldBe(1);
        method.Body.Instructions.Any(i => i.OpCode == OpCodes.Switch).ShouldBeFalse();
        method.Body.Instructions.Any(i => i.OpCode.FlowControl == FlowControl.Cond_Branch).ShouldBeTrue();
        method.Body.Instructions.Any(i => i.OpCode == OpCodes.Throw).ShouldBeTrue();
    }

    [Fact]
    public async Task ControlFlow_DoesNotSplitPrefixFromInstruction()
    {
        // Prefixes have stack delta 0; splitting after volatile. produces unverifiable IL.
        var module = CreateTestModule();
        var type = CreateTestType(module, "Machine", isPublic: true);
        var field = new FieldDefUser(
            "Flag",
            new FieldSig(module.CorLibTypes.Int32),
            FieldAttributes.Public | FieldAttributes.Static);
        type.Fields.Add(field);

        var method = new MethodDefUser(
            "Compute",
            MethodSig.CreateStatic(module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        var body = new CilBody { InitLocals = true };
        var x = new Local(module.CorLibTypes.Int32);
        body.Variables.Add(x);
        body.Instructions.Add(Instruction.CreateLdcI4(7));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, x));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, x));
        body.Instructions.Add(Instruction.CreateLdcI4(35));
        body.Instructions.Add(Instruction.Create(OpCodes.Add));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, x));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, x));
        body.Instructions.Add(Instruction.CreateLdcI4(3));
        body.Instructions.Add(Instruction.Create(OpCodes.Mul));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, x));
        body.Instructions.Add(Instruction.Create(OpCodes.Volatile));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, field));
        body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, x));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        method.Body = body;
        type.Methods.Add(method);

        var obfuscator = new ControlFlowObfuscator(new Mock<ILogger<ControlFlowObfuscator>>().Object);
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Switch, Intensity = 100 }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();

        var dir = Path.Combine(Path.GetTempPath(), $"obfy-cf-prefix-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "TestAssembly.dll");
        try
        {
            module.Write(path);
            var alc = new AssemblyLoadContext($"rt-{Guid.NewGuid():N}", isCollectible: true);
            try
            {
                var asm = alc.LoadFromAssemblyPath(path);
                var machine = asm.GetType("TestNamespace.Machine");
                machine.ShouldNotBeNull();
                ((int)machine!.GetMethod("Compute")!.Invoke(null, null)!).ShouldBe(126);
            }
            finally
            {
                alc.Unload();
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task ControlFlow_SwitchMode_AddsStateVariable()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        var method = CreateMethodWithMultipleInstructions(type, "SwitchableMethod", 30);

        var originalVarCount = method.Body.Variables.Count;

        var logger = new Mock<ILogger<ControlFlowObfuscator>>();
        var obfuscator = new ControlFlowObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Switch, Intensity = 100 }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert - Switch mode flattens this linear method and adds state variable(s) (1 for XorOffset/Affine, 3 for Feistel2)
        result.Success.ShouldBeTrue();
        result.Statistics.MethodsControlFlowObfuscated.ShouldBe(1);
        method.Body.Variables.Count.ShouldBeGreaterThanOrEqualTo(originalVarCount + 1);
    }

    [Fact]
    public async Task ControlFlow_LinearFlatten_UsesRandomDispatcherStates()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        var method = CreateMethodWithMultipleInstructions(type, "Linear", 30);

        var obfuscator = new ControlFlowObfuscator(new Mock<ILogger<ControlFlowObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Switch, Intensity = 100 }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();

        method.Body.Instructions.Any(i => i.OpCode == OpCodes.Switch).ShouldBeTrue();
        method.Body.Instructions.Any(i => i.OpCode == OpCodes.Beq).ShouldBeFalse();

        var stateVar = method.Body.Variables.Last();
        var instructions = method.Body.Instructions;
        var initialState = TryReadLdcI4(instructions[0]);
        initialState.ShouldNotBeNull();
        instructions[1].OpCode.ShouldBe(OpCodes.Stloc);
        Equals(instructions[1].Operand, stateVar).ShouldBeTrue();

        var stateDeltas = new List<int>();
        for (var i = 2; i < instructions.Count - 2; i++)
        {
            if (instructions[i].OpCode == OpCodes.Ldloc && Equals(instructions[i].Operand, stateVar) &&
                TryReadLdcI4(instructions[i + 1]) is { } delta &&
                (instructions[i + 2].OpCode == OpCodes.Xor || instructions[i + 2].OpCode == OpCodes.Add) &&
                instructions[i + 3].OpCode == OpCodes.Stloc && Equals(instructions[i + 3].Operand, stateVar))
            {
                stateDeltas.Add(delta);
            }
        }

        stateDeltas.Count.ShouldBeGreaterThan(0);
        stateDeltas.Distinct().Count().ShouldBeGreaterThan(1);
    }

    [Fact]
    public async Task ControlFlow_OpaquePredicate_UsesMultipleRuntimeSources()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        // Use a method with no live Int32/Int64 variables so every predicate exercises runtime sources deterministically.
        var method = new MethodDefUser(
            "PredicateMethod",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Public | MethodAttributes.Static)
        {
            Body = new CilBody { InitLocals = false }
        };
        for (var i = 0; i < 40; i++)
            method.Body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(method);

        var obfuscator = new ControlFlowObfuscator(new Mock<ILogger<ControlFlowObfuscator>>().Object, seed: 42);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.OpaquePredicate, Intensity = 100 }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();

        var runtimeCalls = method.Body.Instructions
            .Select(i => i.Operand as IMethod)
            .Where(m => m != null)
            .Select(m => m!.Name.String)
            .Where(n => n is "get_TickCount" or "get_TickCount64" or "get_ProcessorCount"
                or "get_CurrentManagedThreadId" or "get_MaxGeneration")
            .Distinct()
            .ToList();

        runtimeCalls.Count.ShouldBeGreaterThan(1);
    }

    [Fact]
    public async Task ControlFlow_OpaquePredicate_DoesNotEmitTickCount64OnClassicCorlib()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        for (var i = 0; i < 20; i++)
            CreateMethodWithMultipleInstructions(type, "PredicateMethod" + i, 40);

        var obfuscator = new ControlFlowObfuscator(new Mock<ILogger<ControlFlowObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.OpaquePredicate, Intensity = 100 }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();

        var names = type.Methods
            .Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions)
            .Select(i => i.Operand as IMethod)
            .Where(m => m != null)
            .Select(m => m!.Name.String)
            .ToList();
        names.ShouldNotContain("get_TickCount64");
        names.ShouldContain("get_TickCount");
    }

    [Fact]
    public async Task ControlFlow_OpaquePredicate_AtDeepStackSites_StillLoadsAndRuns()
    {
        // Regression: a predicate pushes up to three values above the stack depth where it is
        // inserted, but maxstack was only floored at 8. A random predicate form landing on a site
        // already six deep needed nine, and the JIT rejected the whole method with
        // InvalidProgramException - intermittently, because the form is rolled per site. This is
        // what made the Virtualization full-pipeline tests flaky (the injected interpreter has one
        // six-deep site). 100 six-deep sites make rolling the three-deep form somewhere a near
        // certainty ((6/7)^100 chance of missing it), so the unfixed code fails reliably.
        const int blocks = 100;
        var module = CreateTestModule();
        var type = CreateTestType(module, "Machine", isPublic: true);
        AddDeepStackSumMethod(type, "Sum", blocks);

        var obfuscator = new ControlFlowObfuscator(new Mock<ILogger<ControlFlowObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.OpaquePredicate, Intensity = 100 }
        });

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.MethodsControlFlowObfuscated.ShouldBe(1);

        var dir = Path.Combine(Path.GetTempPath(), $"obfy-cf-deep-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "TestAssembly.dll");
        try
        {
            module.Write(path);
            var alc = new AssemblyLoadContext($"rt-{Guid.NewGuid():N}", isCollectible: true);
            try
            {
                var machine = alc.LoadFromAssemblyPath(path).GetType("TestNamespace.Machine");
                machine.ShouldNotBeNull();
                // 1+2+3+4+5+6 = 21 per block, 100 blocks.
                ((int)machine!.GetMethod("Sum")!.Invoke(null, null)!).ShouldBe(2100);
            }
            finally
            {
                alc.Unload();
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task ControlFlow_UnknownMode_FailsTheRun()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        CreateMethodWithMultipleInstructions(type, "Go", 20);

        var obfuscator = new ControlFlowObfuscator(new Mock<ILogger<ControlFlowObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            ControlFlow = { Enabled = true, Mode = (ControlFlowMode)999, Intensity = 100 }
        });

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage!.ShouldContain("ControlFlowMode");
    }

    [Fact]
    public async Task ControlFlow_DoesNotObfuscateCalliTrampolines()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "App");
        var target = CreateTestMethod(type, "Target");
        var trampoline = new MethodDefUser(
            "Proxy",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static);
        var body = new CilBody();
        var calliSig = MethodSig.CreateStatic(module.CorLibTypes.Void);
        body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        body.Instructions.Add(Instruction.Create(OpCodes.Nop));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldftn, target));
        body.Instructions.Add(Instruction.Create(OpCodes.Calli, calliSig));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        trampoline.Body = body;
        type.Methods.Add(trampoline);

        var originalCount = trampoline.Body.Instructions.Count;
        var obfuscator = new ControlFlowObfuscator(new Mock<ILogger<ControlFlowObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Switch, Intensity = 100 }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        trampoline.Body.Instructions.Count.ShouldBe(originalCount);
        trampoline.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Calli);
    }

    [Fact]
    public async Task ControlFlow_OpaquePredicate_InsertsPredicates()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        var method = CreateMethodWithMultipleInstructions(type, "PredicateMethod", 25);

        var originalCount = method.Body.Instructions.Count;

        var logger = new Mock<ILogger<ControlFlowObfuscator>>();
        var obfuscator = new ControlFlowObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.OpaquePredicate, Intensity = 100 }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        await obfuscator.ObfuscateAsync(context);

        // Assert - Opaque predicates add instructions
        method.Body.Instructions.Count.ShouldBeGreaterThan(originalCount);
    }

    [Fact]
    public void ControlFlow_Properties_AreCorrect()
    {
        var logger = new Mock<ILogger<ControlFlowObfuscator>>();
        var obfuscator = new ControlFlowObfuscator(logger.Object);

        obfuscator.Name.ShouldBe("ControlFlow");
        obfuscator.Priority.ShouldBe(30);
        obfuscator.SupportsTargetType(TargetType.Assembly).ShouldBeTrue();
        obfuscator.SupportsTargetType(TargetType.SourceCode).ShouldBeFalse();
    }

    [Fact]
    public void ControlFlow_IsEnabled_RespectsSettings()
    {
        var logger = new Mock<ILogger<ControlFlowObfuscator>>();
        var obfuscator = new ControlFlowObfuscator(logger.Object);

        var enabledSettings = new ObfySettings { ControlFlow = { Enabled = true } };
        var disabledSettings = new ObfySettings { ControlFlow = { Enabled = false } };

        obfuscator.IsEnabled(enabledSettings).ShouldBeTrue();
        obfuscator.IsEnabled(disabledSettings).ShouldBeFalse();
    }

    #endregion

    #region AntiDebugObfuscator Tests

    [Fact]
    public async Task AntiDebug_InjectsAntiDebugType()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");

        // Create entry point
        var entryPoint = new MethodDefUser(
            "Main",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Public | MethodAttributes.Static);
        var body = new CilBody();
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        entryPoint.Body = body;
        type.Methods.Add(entryPoint);
        module.EntryPoint = entryPoint;

        var logger = new Mock<ILogger<AntiDebugObfuscator>>();
        var obfuscator = new AntiDebugObfuscator(logger.Object);

        var settings = new ObfySettings { Protection = { AntiDebug = true } };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        var antiDebugType = module.Types.FirstOrDefault(t => t.Name == "<AntiDebug>");
        antiDebugType.ShouldNotBeNull();
    }

    [Fact]
    public async Task AntiDebug_InjectsCheckMethod()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");

        var entryPoint = new MethodDefUser(
            "Main",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Public | MethodAttributes.Static);
        var body = new CilBody();
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        entryPoint.Body = body;
        type.Methods.Add(entryPoint);
        module.EntryPoint = entryPoint;

        var logger = new Mock<ILogger<AntiDebugObfuscator>>();
        var obfuscator = new AntiDebugObfuscator(logger.Object);

        var settings = new ObfySettings { Protection = { AntiDebug = true } };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        await obfuscator.ObfuscateAsync(context);

        // Assert
        var antiDebugType = module.Types.First(t => t.Name == "<AntiDebug>");
        antiDebugType.FindMethod("Check").ShouldNotBeNull();
    }

    [Fact]
    public async Task AntiDebug_InstrumentsEntryPoint()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");

        var entryPoint = new MethodDefUser(
            "Main",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Public | MethodAttributes.Static);
        var body = new CilBody();
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        entryPoint.Body = body;
        type.Methods.Add(entryPoint);
        module.EntryPoint = entryPoint;

        var originalCount = entryPoint.Body.Instructions.Count;

        var logger = new Mock<ILogger<AntiDebugObfuscator>>();
        var obfuscator = new AntiDebugObfuscator(logger.Object);

        var settings = new ObfySettings { Protection = { AntiDebug = true } };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        await obfuscator.ObfuscateAsync(context);

        // Assert - Entry point should have additional call instruction
        entryPoint.Body.Instructions.Count.ShouldBeGreaterThan(originalCount);
        entryPoint.Body.Instructions[0].OpCode.ShouldBe(OpCodes.Call);
    }

    [Fact]
    public void AntiDebug_Properties_AreCorrect()
    {
        var logger = new Mock<ILogger<AntiDebugObfuscator>>();
        var obfuscator = new AntiDebugObfuscator(logger.Object);

        obfuscator.Name.ShouldBe("AntiDebug");
        obfuscator.Priority.ShouldBe((int)ObfuscationPhase.AntiDebug);
        obfuscator.SupportsTargetType(TargetType.Assembly).ShouldBeTrue();
        obfuscator.SupportsTargetType(TargetType.SourceCode).ShouldBeFalse();
    }

    [Fact]
    public void AntiDebug_IsEnabled_RespectsSettings()
    {
        var logger = new Mock<ILogger<AntiDebugObfuscator>>();
        var obfuscator = new AntiDebugObfuscator(logger.Object);

        var enabledSettings = new ObfySettings { Protection = { AntiDebug = true } };
        var disabledSettings = new ObfySettings { Protection = { AntiDebug = false } };

        obfuscator.IsEnabled(enabledSettings).ShouldBeTrue();
        obfuscator.IsEnabled(disabledSettings).ShouldBeFalse();
    }

    [Fact]
    public async Task AntiDebug_CheckUsesRemoteDebuggerAndTiming()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "App");
        var entry = CreateTestMethod(type, "Main", isPublic: true);
        module.EntryPoint = entry;

        var obfuscator = new AntiDebugObfuscator(new Mock<ILogger<AntiDebugObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { AntiDebug = true } });
        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();

        var anti = module.Types.First(t => t.Name == "<AntiDebug>");
        anti.FindMethod("CheckRemoteDebuggerPresent").ShouldNotBeNull();
        anti.FindMethod("GetCurrentProcess").ShouldNotBeNull();

        var check = anti.FindMethod("Check")!;
        var names = check.Body.Instructions
            .Select(i => i.Operand as IMethod)
            .Where(m => m != null)
            .Select(m => m!.Name.String)
            .ToList();
        names.ShouldContain("CheckRemoteDebuggerPresent");
        names.ShouldContain("GetCurrentProcess");
        names.Count(n => n == "get_TickCount").ShouldBeGreaterThanOrEqualTo(2);
        names.ShouldContain("FailFast");
        check.Body.Instructions.Any(i => i.OpCode == OpCodes.Throw).ShouldBeTrue();
        TickDeltaKillsProcess(check).ShouldBeFalse();
    }

    [Fact]
    public async Task AntiDebug_ScattersChecksIntoUserMethods()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Work");
        var a = CreateTestMethod(type, "A");
        var b = CreateTestMethod(type, "B");
        var c = CreateTestMethod(type, "C");
        foreach (var m in new[] { a, b, c })
        {
            m.Body.Instructions.Clear();
            for (var i = 0; i < 7; i++)
                m.Body.Instructions.Add(Instruction.Create(OpCodes.Nop));
            m.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        }
        var entry = CreateTestMethod(type, "Main", isPublic: true);
        module.EntryPoint = entry;

        var obfuscator = new AntiDebugObfuscator(new Mock<ILogger<AntiDebugObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { AntiDebug = true } });
        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.ProtectionsApplied.ShouldBeGreaterThan(2);

        foreach (var method in new[] { a, b, c, entry })
        {
            method.Body.Instructions[0].OpCode.ShouldBe(OpCodes.Call);
            ((IMethod)method.Body.Instructions[0].Operand).Name.String.ShouldBe("Check");
        }

        var cctor = module.GlobalType.FindStaticConstructor();
        cctor.ShouldNotBeNull();
        cctor!.Body.Instructions[0].OpCode.ShouldBe(OpCodes.Call);
        var initCall = (IMethod)cctor.Body.Instructions[0].Operand;
        initCall.Name.String.ShouldBe("Check");
        initCall.DeclaringType.Name.String.ShouldBe("<AntiDebug>");
    }

    [Fact]
    public async Task AntiDebug_CheckCatchesDllNotFoundAndEntryPointNotFound()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "App");
        var entry = CreateTestMethod(type, "Main", isPublic: true);
        module.EntryPoint = entry;

        var obfuscator = new AntiDebugObfuscator(new Mock<ILogger<AntiDebugObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { AntiDebug = true } });
        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();

        var check = module.Types.First(t => t.Name == "<AntiDebug>").FindMethod("Check")!;
        var catchNames = check.Body.ExceptionHandlers
            .Select(h => h.CatchType?.Name.String)
            .ToList();
        catchNames.ShouldContain("DllNotFoundException");
        catchNames.ShouldContain("EntryPointNotFoundException");
    }

    #endregion

    #region AntiTamperObfuscator Tests

    [Fact]
    public async Task AntiTamper_InjectsAntiTamperType()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");

        // Create entry point
        var entryPoint = new MethodDefUser(
            "Main",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Public | MethodAttributes.Static);
        var body = new CilBody();
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        entryPoint.Body = body;
        type.Methods.Add(entryPoint);
        module.EntryPoint = entryPoint;

        var logger = new Mock<ILogger<AntiTamperObfuscator>>();
        var obfuscator = new AntiTamperObfuscator(logger.Object);

        var settings = new ObfySettings { Protection = { AntiTamper = { Enabled = true } } };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        var antiTamperType = module.Types.FirstOrDefault(t => t.Name == "<AntiTamper>");
        antiTamperType.ShouldNotBeNull();
    }

    [Fact]
    public async Task AntiTamper_InjectsVerifyMethod()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");

        var entryPoint = new MethodDefUser(
            "Main",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Public | MethodAttributes.Static);
        var body = new CilBody();
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        entryPoint.Body = body;
        type.Methods.Add(entryPoint);
        module.EntryPoint = entryPoint;

        var logger = new Mock<ILogger<AntiTamperObfuscator>>();
        var obfuscator = new AntiTamperObfuscator(logger.Object);

        var settings = new ObfySettings { Protection = { AntiTamper = { Enabled = true } } };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        await obfuscator.ObfuscateAsync(context);

        // Assert
        var antiTamperType = module.Types.First(t => t.Name == "<AntiTamper>");
        antiTamperType.FindMethod("Verify").ShouldNotBeNull();
    }

    [Fact]
    public async Task AntiTamper_InjectsHashField()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");

        var entryPoint = new MethodDefUser(
            "Main",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Public | MethodAttributes.Static);
        var body = new CilBody();
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        entryPoint.Body = body;
        type.Methods.Add(entryPoint);
        module.EntryPoint = entryPoint;

        var logger = new Mock<ILogger<AntiTamperObfuscator>>();
        var obfuscator = new AntiTamperObfuscator(logger.Object);

        var settings = new ObfySettings { Protection = { AntiTamper = { Enabled = true } } };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        await obfuscator.ObfuscateAsync(context);

        // Assert
        var antiTamperType = module.Types.First(t => t.Name == "<AntiTamper>");
        var blobField = antiTamperType.Fields.FirstOrDefault(f => f.Name == "_blob");
        blobField.ShouldNotBeNull();
        blobField.HasFieldRVA.ShouldBeTrue();
        antiTamperType.FindMethod("Verify").ShouldNotBeNull();
        antiTamperType.FindMethod("FindHashOffset").ShouldNotBeNull();
    }

    [Fact]
    public async Task AntiTamper_InstrumentsEntryPoint()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");

        var entryPoint = new MethodDefUser(
            "Main",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Public | MethodAttributes.Static);
        var body = new CilBody();
        body.Instructions.Add(Instruction.CreateLdcI4(0));
        body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        entryPoint.Body = body;
        type.Methods.Add(entryPoint);
        module.EntryPoint = entryPoint;

        var originalCount = entryPoint.Body.Instructions.Count;

        var logger = new Mock<ILogger<AntiTamperObfuscator>>();
        var obfuscator = new AntiTamperObfuscator(logger.Object);

        var settings = new ObfySettings { Protection = { AntiTamper = { Enabled = true, CheckEntryPoint = true } } };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        await obfuscator.ObfuscateAsync(context);

        // Assert
        entryPoint.Body.Instructions.Count.ShouldBeGreaterThan(originalCount);
        entryPoint.Body.Instructions[0].OpCode.ShouldBe(OpCodes.Call);
    }

    [Fact]
    public async Task AntiTamper_InstrumentsModuleInitializer()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");

        var logger = new Mock<ILogger<AntiTamperObfuscator>>();
        var obfuscator = new AntiTamperObfuscator(logger.Object);

        var settings = new ObfySettings { Protection = { AntiTamper = { Enabled = true, CheckModuleInitializer = true, CheckEntryPoint = false } } };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        result.Statistics.ProtectionsApplied.ShouldBeGreaterThan(0);

        // Module initializer should be created and instrumented
        var globalType = module.GlobalType;
        globalType.ShouldNotBeNull();
        var cctor = globalType.Methods.FirstOrDefault(m => m.IsStaticConstructor);
        cctor.ShouldNotBeNull();
    }

    [Fact]
    public async Task AntiTamper_StoresMetadataInContext()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");

        var entryPoint = new MethodDefUser(
            "Main",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Public | MethodAttributes.Static);
        var body = new CilBody();
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        entryPoint.Body = body;
        type.Methods.Add(entryPoint);
        module.EntryPoint = entryPoint;

        var logger = new Mock<ILogger<AntiTamperObfuscator>>();
        var obfuscator = new AntiTamperObfuscator(logger.Object);

        var settings = new ObfySettings { Protection = { AntiTamper = { Enabled = true } } };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        await obfuscator.ObfuscateAsync(context);

        // Assert
        context.AntiTamperMetadata.ShouldNotBeNull();
        context.AntiTamperMetadata!.BlobField.ShouldNotBeNull();
        context.AntiTamperMetadata.Marker.ShouldNotBeNull();
        context.AntiTamperMetadata.Marker!.Length.ShouldBe(AntiTamperMetadata.MagicSize);
    }

    [Fact]
    public void AntiTamper_Properties_AreCorrect()
    {
        var logger = new Mock<ILogger<AntiTamperObfuscator>>();
        var obfuscator = new AntiTamperObfuscator(logger.Object);

        obfuscator.Name.ShouldBe("AntiTamper");
        obfuscator.Priority.ShouldBe((int)ObfuscationPhase.AntiTamper);
        obfuscator.SupportsTargetType(TargetType.Assembly).ShouldBeTrue();
        obfuscator.SupportsTargetType(TargetType.SourceCode).ShouldBeFalse();
    }

    [Fact]
    public void AntiTamper_IsEnabled_RespectsSettings()
    {
        var logger = new Mock<ILogger<AntiTamperObfuscator>>();
        var obfuscator = new AntiTamperObfuscator(logger.Object);

        var enabledSettings = new ObfySettings { Protection = { AntiTamper = { Enabled = true } } };
        var disabledSettings = new ObfySettings { Protection = { AntiTamper = { Enabled = false } } };

        obfuscator.IsEnabled(enabledSettings).ShouldBeTrue();
        obfuscator.IsEnabled(disabledSettings).ShouldBeFalse();
    }

    [Fact]
    public async Task AntiTamper_SkipsWhenDisabled()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");

        var entryPoint = new MethodDefUser(
            "Main",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Public | MethodAttributes.Static);
        var body = new CilBody();
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        entryPoint.Body = body;
        type.Methods.Add(entryPoint);
        module.EntryPoint = entryPoint;

        var logger = new Mock<ILogger<AntiTamperObfuscator>>();
        var obfuscator = new AntiTamperObfuscator(logger.Object);

        // The pipeline gates each obfuscator on IsEnabled, so a disabled setting must report false
        // (and an enabled one true). This is the mechanism that prevents injection when disabled.
        obfuscator.IsEnabled(new ObfySettings { Protection = { AntiTamper = { Enabled = false } } }).ShouldBeFalse();
        obfuscator.IsEnabled(new ObfySettings { Protection = { AntiTamper = { Enabled = true } } }).ShouldBeTrue();
    }

    #endregion

    #region MetadataRemovalObfuscator Tests

    [Fact]
    public async Task MetadataRemoval_RemovesDebuggableAttribute()
    {
        // Arrange
        var module = CreateTestModule();

        // Add DebuggableAttribute to module
        var attrType = module.CorLibTypes.GetTypeRef("System.Diagnostics", "DebuggableAttribute");
        var attr = new CustomAttribute(new MemberRefUser(module, ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.Boolean, module.CorLibTypes.Boolean),
            attrType));
        attr.ConstructorArguments.Add(new CAArgument(module.CorLibTypes.Boolean, true));
        attr.ConstructorArguments.Add(new CAArgument(module.CorLibTypes.Boolean, true));
        module.CustomAttributes.Add(attr);

        var logger = new Mock<ILogger<MetadataRemovalObfuscator>>();
        var obfuscator = new MetadataRemovalObfuscator(logger.Object);

        var settings = new ObfySettings { Metadata = { RemoveDebugInfo = true } };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        result.Statistics.MetadataItemsRemoved.ShouldBeGreaterThan(0);
        module.CustomAttributes.ShouldNotContain(a =>
            a.TypeFullName == "System.Diagnostics.DebuggableAttribute");
    }

    [Fact]
    public async Task MetadataRemoval_ClearsLocalVariableNames()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");

        var method = new MethodDefUser(
            "TestMethod",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody();
        var local = new Local(module.CorLibTypes.Int32) { Name = "myVariable" };
        body.Variables.Add(local);
        body.Instructions.Add(Instruction.CreateLdcI4(0));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, local));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        method.Body = body;
        type.Methods.Add(method);

        var logger = new Mock<ILogger<MetadataRemovalObfuscator>>();
        var obfuscator = new MetadataRemovalObfuscator(logger.Object);

        var settings = new ObfySettings { Metadata = { RemoveDebugInfo = true } };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        await obfuscator.ObfuscateAsync(context);

        // Assert
        local.Name.ShouldBeNull();
    }

    [Fact]
    public async Task MetadataRemoval_RemovesCompilerGeneratedAttributes()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");

        // Add CompilerGeneratedAttribute
        var attrType = module.CorLibTypes.GetTypeRef("System.Runtime.CompilerServices", "CompilerGeneratedAttribute");
        var attr = new CustomAttribute(new MemberRefUser(module, ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void),
            attrType));
        type.CustomAttributes.Add(attr);

        var logger = new Mock<ILogger<MetadataRemovalObfuscator>>();
        var obfuscator = new MetadataRemovalObfuscator(logger.Object);

        var settings = new ObfySettings { Metadata = { RemoveAttributes = true } };
        var context = PipelineContext.ForAssembly(module, settings);

        var initialCount = type.CustomAttributes.Count;

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        type.CustomAttributes.Count.ShouldBeLessThan(initialCount);
    }

    [Fact]
    public async Task MetadataRemoval_PreservesRuntimeCompatibilityAndCompilationRelaxations()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");

        var relaxType = module.CorLibTypes.GetTypeRef("System.Runtime.CompilerServices", "CompilationRelaxationsAttribute");
        type.CustomAttributes.Add(new CustomAttribute(
            new MemberRefUser(module, ".ctor",
                MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.Int32),
                relaxType),
            new CAArgument[] { new(module.CorLibTypes.Int32, 8) }));

        var compatType = module.CorLibTypes.GetTypeRef("System.Runtime.CompilerServices", "RuntimeCompatibilityAttribute");
        type.CustomAttributes.Add(new CustomAttribute(
            new MemberRefUser(module, ".ctor",
                MethodSig.CreateInstance(module.CorLibTypes.Void),
                compatType)));

        var generatedType = module.CorLibTypes.GetTypeRef("System.Runtime.CompilerServices", "CompilerGeneratedAttribute");
        type.CustomAttributes.Add(new CustomAttribute(
            new MemberRefUser(module, ".ctor",
                MethodSig.CreateInstance(module.CorLibTypes.Void),
                generatedType)));

        var obfuscator = new MetadataRemovalObfuscator(new Mock<ILogger<MetadataRemovalObfuscator>>().Object);
        var settings = new ObfySettings { Metadata = { RemoveAttributes = true } };
        var context = PipelineContext.ForAssembly(module, settings);

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();

        type.CustomAttributes.ShouldContain(a => a.TypeFullName.Contains("CompilationRelaxationsAttribute"));
        type.CustomAttributes.ShouldContain(a => a.TypeFullName.Contains("RuntimeCompatibilityAttribute"));
        type.CustomAttributes.ShouldNotContain(a => a.TypeFullName.Contains("CompilerGeneratedAttribute"));
    }

    [Fact]
    public async Task MetadataRemoval_StripsXmlResources()
    {
        // Arrange
        var module = CreateTestModule();

        var doc = new EmbeddedResource(
            "Lib.xml",
            System.Text.Encoding.UTF8.GetBytes("<doc><assembly><name>Lib</name></assembly><members></members></doc>"));
        var config = new EmbeddedResource(
            "config.xml",
            System.Text.Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><settings>keep</settings>"));
        module.Resources.Add(doc);
        module.Resources.Add(config);

        var logger = new Mock<ILogger<MetadataRemovalObfuscator>>();
        var obfuscator = new MetadataRemovalObfuscator(logger.Object);

        var settings = new ObfySettings { Metadata = { StripDocumentation = true } };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        module.Resources.ShouldNotContain(r => r.Name == "Lib.xml");
        module.Resources.ShouldContain(r => r.Name == "config.xml");
    }

    [Fact]
    public async Task MetadataRemoval_ShortNameExclusion_KeepsAttribute()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        var attrType = module.CorLibTypes.GetTypeRef("System.Runtime.CompilerServices", "CompilerGeneratedAttribute");
        type.CustomAttributes.Add(new CustomAttribute(new MemberRefUser(
            module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void), attrType)));

        var obfuscator = new MetadataRemovalObfuscator(new Mock<ILogger<MetadataRemovalObfuscator>>().Object);
        var settings = new ObfySettings
        {
            Metadata = { RemoveAttributes = true },
            Exclusions = { Attributes = ["CompilerGeneratedAttribute"] }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        type.CustomAttributes.ShouldContain(a => a.TypeFullName.Contains("CompilerGeneratedAttribute"));
    }

    [Fact]
    public void MetadataRemoval_Properties_AreCorrect()
    {
        var logger = new Mock<ILogger<MetadataRemovalObfuscator>>();
        var obfuscator = new MetadataRemovalObfuscator(logger.Object);

        obfuscator.Name.ShouldBe("MetadataRemoval");
        obfuscator.Priority.ShouldBe(90);
        obfuscator.SupportsTargetType(TargetType.Assembly).ShouldBeTrue();
        obfuscator.SupportsTargetType(TargetType.SourceCode).ShouldBeFalse();
    }

    [Fact]
    public void MetadataRemoval_IsEnabled_RespectsSettings()
    {
        var logger = new Mock<ILogger<MetadataRemovalObfuscator>>();
        var obfuscator = new MetadataRemovalObfuscator(logger.Object);

        var enabledSettings = new ObfySettings { Metadata = { RemoveDebugInfo = true } };
        var disabledSettings = new ObfySettings { Metadata = { RemoveDebugInfo = false, RemoveAttributes = false, StripDocumentation = false } };

        obfuscator.IsEnabled(enabledSettings).ShouldBeTrue();
        obfuscator.IsEnabled(disabledSettings).ShouldBeFalse();
    }

    #endregion

    #region ResourceEncryptionObfuscator Tests

    [Fact]
    public async Task ResourceEncryption_EncryptsEmbeddedResources()
    {
        // Arrange
        var module = CreateTestModule();
        var resourceData = new byte[] { 0x48, 0x65, 0x6C, 0x6C, 0x6F }; // "Hello"
        var resource = new EmbeddedResource("TestResource.dat", resourceData);
        module.Resources.Add(resource);

        var logger = new Mock<ILogger<ResourceEncryptionObfuscator>>();
        var obfuscator = new ResourceEncryptionObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            ResourceEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Aes256 }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        result.Statistics.ResourcesEncrypted.ShouldBe(1);

        var remaining = module.Resources.OfType<EmbeddedResource>().FirstOrDefault(r => r.Name == "TestResource.dat");
        remaining.ShouldNotBeNull();
        remaining.CreateReader().ToArray().ShouldNotBe(resourceData);

        // Decryptor type should be injected
        var decryptorType = module.Types.FirstOrDefault(t => t.Name == "<ResourceDecryptor>");
        decryptorType.ShouldNotBeNull();
    }

    [Fact]
    public async Task ResourceEncryption_XorAlgorithm_EncryptsResources()
    {
        // Arrange
        var module = CreateTestModule();
        var resourceData = new byte[] { 0x54, 0x65, 0x73, 0x74 }; // "Test"
        var resource = new EmbeddedResource("Config.json", resourceData);
        module.Resources.Add(resource);

        var logger = new Mock<ILogger<ResourceEncryptionObfuscator>>();
        var obfuscator = new ResourceEncryptionObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            ResourceEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Xor }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        result.Statistics.ResourcesEncrypted.ShouldBe(1);
    }

    [Fact]
    public async Task ResourceEncryption_RespectsIncludePatterns()
    {
        // Arrange
        var module = CreateTestModule();
        module.Resources.Add(new EmbeddedResource("Data.json", new byte[] { 0x7B, 0x7D }));
        module.Resources.Add(new EmbeddedResource("Image.png", new byte[] { 0x89, 0x50 }));
        module.Resources.Add(new EmbeddedResource("Config.xml", new byte[] { 0x3C, 0x3F }));

        var logger = new Mock<ILogger<ResourceEncryptionObfuscator>>();
        var obfuscator = new ResourceEncryptionObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            ResourceEncryption = new ResourceEncryptionSettings
            {
                Enabled = true,
                IncludePatterns = new List<string> { "*.json", "*.xml" }
            }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        result.Statistics.ResourcesEncrypted.ShouldBe(2); // json and xml, not png
        module.Resources.ShouldContain(r => r.Name == "Image.png");
    }

    [Fact]
    public async Task ResourceEncryption_RespectsExcludePatterns()
    {
        // Arrange
        var module = CreateTestModule();
        module.Resources.Add(new EmbeddedResource("Data.json", new byte[] { 0x7B, 0x7D }));
        module.Resources.Add(new EmbeddedResource("System.resources", new byte[] { 0x00, 0x01 }));

        var logger = new Mock<ILogger<ResourceEncryptionObfuscator>>();
        var obfuscator = new ResourceEncryptionObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            ResourceEncryption = new ResourceEncryptionSettings
            {
                Enabled = true,
                IncludePatterns = new List<string> { "*" },
                ExcludePatterns = new List<string> { "*.resources" }
            }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        result.Statistics.ResourcesEncrypted.ShouldBe(1); // Only json, not .resources
        module.Resources.ShouldContain(r => r.Name == "System.resources");
    }

    [Fact]
    public async Task ResourceEncryption_HardSkipsEmbeddedDependenciesEvenIfExcludeCleared()
    {
        var module = CreateTestModule();
        var packed = new byte[] { 0x4D, 0x5A, 0x90, 0x00 };
        module.Resources.Add(new EmbeddedResource("Obfy.Embedded.Dep.dll", packed));
        module.Resources.Add(new EmbeddedResource("secret.bin", new byte[] { 4, 5, 6 }));

        var obfuscator = new ResourceEncryptionObfuscator(new Mock<ILogger<ResourceEncryptionObfuscator>>().Object);
        var settings = new ObfySettings
        {
            ResourceEncryption = new ResourceEncryptionSettings
            {
                Enabled = true,
                IncludePatterns = new List<string> { "*" },
                ExcludePatterns = new List<string>()
            }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.ResourcesEncrypted.ShouldBe(1);
        var embedded = (EmbeddedResource)module.Resources.Single(r => r.Name == "Obfy.Embedded.Dep.dll");
        embedded.CreateReader().ToArray().ShouldBe(packed);
        context.SkippedItems.ShouldContain(s => s.ItemName == "Obfy.Embedded.Dep.dll");
    }

    [Fact]
    public async Task ResourceEncryption_DisabledWhenSettingFalse()
    {
        // Arrange
        var module = CreateTestModule();
        module.Resources.Add(new EmbeddedResource("Test.dat", new byte[] { 0x01, 0x02 }));

        var logger = new Mock<ILogger<ResourceEncryptionObfuscator>>();
        var obfuscator = new ResourceEncryptionObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            ResourceEncryption = { Enabled = false }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act - shouldn't run because IsEnabled returns false
        obfuscator.IsEnabled(settings).ShouldBeFalse();
    }

    [Fact]
    public async Task ResourceEncryption_NoResourcesReturnsSuccess()
    {
        // Arrange
        var module = CreateTestModule();
        // No resources added

        var logger = new Mock<ILogger<ResourceEncryptionObfuscator>>();
        var obfuscator = new ResourceEncryptionObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            ResourceEncryption = { Enabled = true }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        result.Statistics.ResourcesEncrypted.ShouldBe(0);
    }

    [Fact]
    public async Task ResourceEncryption_RecordsExcludedResources()
    {
        var module = CreateTestModule();
        module.Resources.Add(new EmbeddedResource("keep.resources", new byte[] { 1, 2, 3 }));
        module.Resources.Add(new EmbeddedResource("secret.bin", new byte[] { 4, 5, 6 }));

        var obfuscator = new ResourceEncryptionObfuscator(new Mock<ILogger<ResourceEncryptionObfuscator>>().Object);
        var settings = new ObfySettings
        {
            ResourceEncryption =
            {
                Enabled = true,
                IncludePatterns = new List<string> { "*" },
                ExcludePatterns = new List<string> { "*.resources" }
            }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.ResourcesEncrypted.ShouldBe(1);
        context.SkippedItems.ShouldContain(s =>
            s.Reason == SkipReason.ResourceExcluded &&
            s.ItemType == SkippedItemType.Resource &&
            s.ItemName == "keep.resources");
    }

    [Fact]
    public async Task ResourceEncryption_InjectsDecryptorWithLoaderMethod()
    {
        // Arrange
        var module = CreateTestModule();
        module.Resources.Add(new EmbeddedResource("Test.dat", new byte[] { 0x01, 0x02, 0x03 }));

        var logger = new Mock<ILogger<ResourceEncryptionObfuscator>>();
        var obfuscator = new ResourceEncryptionObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            ResourceEncryption = { Enabled = true }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        await obfuscator.ObfuscateAsync(context);

        // Assert
        var decryptorType = module.Types.FirstOrDefault(t => t.Name == "<ResourceDecryptor>");
        decryptorType.ShouldNotBeNull();
        decryptorType.FindMethod("LoadResourceStream").ShouldNotBeNull();
        decryptorType.FindMethod(".cctor").ShouldNotBeNull();
    }

    private static void AddResourceReadMethod(TypeDef type, string name)
    {
        // public static byte[] M(string resourceName)
        // {
        //     var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName);
        //     if (s == null) return null;
        //     var ms = new MemoryStream();
        //     s.CopyTo(ms);
        //     return ms.ToArray();
        // }
        var module = type.Module;
        var streamType = new TypeRefUser(module, "System.IO", "Stream", module.CorLibTypes.AssemblyRef);
        var memoryStreamType = new TypeRefUser(module, "System.IO", "MemoryStream", module.CorLibTypes.AssemblyRef);
        var assemblyType = new TypeRefUser(module, "System.Reflection", "Assembly", module.CorLibTypes.AssemblyRef);

        var getExecuting = new MemberRefUser(module, "GetExecutingAssembly",
            MethodSig.CreateStatic(new ClassSig(assemblyType)), assemblyType);
        var getStream = new MemberRefUser(module, "GetManifestResourceStream",
            MethodSig.CreateInstance(new ClassSig(streamType), module.CorLibTypes.String), assemblyType);
        var copyTo = new MemberRefUser(module, "CopyTo",
            MethodSig.CreateInstance(module.CorLibTypes.Void, new ClassSig(streamType)), streamType);
        var toArray = new MemberRefUser(module, "ToArray",
            MethodSig.CreateInstance(new SZArraySig(module.CorLibTypes.Byte)), memoryStreamType);
        var msCtor = new MemberRefUser(module, ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void), memoryStreamType);

        var method = new MethodDefUser(
            name,
            MethodSig.CreateStatic(new SZArraySig(module.CorLibTypes.Byte), module.CorLibTypes.String),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);

        var body = new CilBody { InitLocals = true };
        var s = new Local(new ClassSig(streamType));
        var ms = new Local(new ClassSig(memoryStreamType));
        body.Variables.Add(s);
        body.Variables.Add(ms);

        var read = Instruction.Create(OpCodes.Newobj, msCtor);

        body.Instructions.Add(Instruction.Create(OpCodes.Call, getExecuting));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getStream)); // rewritten to LoadResourceStream
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, s));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, s));
        body.Instructions.Add(Instruction.Create(OpCodes.Brtrue, read));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.Instructions.Add(read);
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, ms));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, s));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, ms));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, copyTo));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, ms));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, toArray));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        method.Body = body;
        type.Methods.Add(method);
    }

    [Theory]
    [InlineData(EncryptionAlgorithm.Xor)]
    [InlineData(EncryptionAlgorithm.Aes256)]
    public async Task ResourceEncryption_RoundTripsEncryptedAndPassesThroughExcluded(EncryptionAlgorithm algorithm)
    {
        // The runtime loader previously decrypted EVERY GetManifestResourceStream result, corrupting
        // resources it never encrypted. This verifies the encrypted resource decrypts back to its
        // original bytes AND an excluded (*.resources) resource is returned untouched.
        var secret = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17 };
        var plain = new byte[] { 200, 201, 202, 203, 204 };

        var module = CreateTestModule();
        module.Resources.Add(new EmbeddedResource("secret.bin", secret, ManifestResourceAttributes.Public));
        module.Resources.Add(new EmbeddedResource("keep.resources", plain, ManifestResourceAttributes.Public));
        var type = CreateTestType(module, "ResHolder", isPublic: true);
        AddResourceReadMethod(type, "Read");

        var logger = new Mock<ILogger<ResourceEncryptionObfuscator>>();
        var obfuscator = new ResourceEncryptionObfuscator(logger.Object);
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            ResourceEncryption =
            {
                Enabled = true,
                Algorithm = algorithm,
                IncludePatterns = new List<string> { "*" },
                ExcludePatterns = new List<string> { "*.resources" }
            }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.ResourcesEncrypted.ShouldBe(1); // secret.bin only

        var dir = Path.Combine(Path.GetTempPath(), $"obfy-res-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "TestAssembly.dll");
        try
        {
            module.Write(path);
            var alc = new AssemblyLoadContext($"rt-{Guid.NewGuid():N}", isCollectible: true);
            try
            {
                var asm = alc.LoadFromAssemblyPath(path);
                var holder = asm.GetType("TestNamespace.ResHolder");
                holder.ShouldNotBeNull();
                var read = holder!.GetMethod("Read");

                var decrypted = (byte[])read!.Invoke(null, new object[] { "secret.bin" })!;
                decrypted.ShouldBe(secret); // encrypted resource decrypts back to original

                var passthrough = (byte[])read.Invoke(null, new object[] { "keep.resources" })!;
                passthrough.ShouldBe(plain); // excluded resource must NOT be altered
            }
            finally
            {
                alc.Unload();
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void ResourceEncryption_Properties_AreCorrect()
    {
        var logger = new Mock<ILogger<ResourceEncryptionObfuscator>>();
        var obfuscator = new ResourceEncryptionObfuscator(logger.Object);

        obfuscator.Name.ShouldBe("ResourceEncryption");
        obfuscator.Priority.ShouldBe(15);
        obfuscator.SupportsTargetType(TargetType.Assembly).ShouldBeTrue();
        obfuscator.SupportsTargetType(TargetType.SourceCode).ShouldBeFalse();
    }

    [Fact]
    public void ResourceEncryption_IsEnabled_RespectsSettings()
    {
        var logger = new Mock<ILogger<ResourceEncryptionObfuscator>>();
        var obfuscator = new ResourceEncryptionObfuscator(logger.Object);

        var enabledSettings = new ObfySettings { ResourceEncryption = { Enabled = true } };
        var disabledSettings = new ObfySettings { ResourceEncryption = { Enabled = false } };

        obfuscator.IsEnabled(enabledSettings).ShouldBeTrue();
        obfuscator.IsEnabled(disabledSettings).ShouldBeFalse();
    }

    #endregion

    #region ConstantEncryptionObfuscator Tests

    private static MethodDef CreateMethodWithConstants(TypeDef type, string name, int intValue, long longValue, float floatValue, double doubleValue)
    {
        var method = new MethodDefUser(
            name,
            MethodSig.CreateStatic(type.Module.CorLibTypes.Void),
            MethodImplAttributes.IL,
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody();

        // ldc.i4 intValue + pop
        body.Instructions.Add(Instruction.CreateLdcI4(intValue));
        body.Instructions.Add(Instruction.Create(OpCodes.Pop));

        // ldc.i8 longValue + pop
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I8, longValue));
        body.Instructions.Add(Instruction.Create(OpCodes.Pop));

        // ldc.r4 floatValue + pop
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_R4, floatValue));
        body.Instructions.Add(Instruction.Create(OpCodes.Pop));

        // ldc.r8 doubleValue + pop
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_R8, doubleValue));
        body.Instructions.Add(Instruction.Create(OpCodes.Pop));

        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        method.Body = body;

        type.Methods.Add(method);
        return method;
    }

    private static void AddConstantReturningMethod(TypeDef type, string name, TypeSig returnType, Instruction loadConstant)
    {
        var method = new MethodDefUser(
            name,
            MethodSig.CreateStatic(returnType),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);

        var body = new CilBody();
        body.Instructions.Add(loadConstant);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        method.Body = body;

        type.Methods.Add(method);
    }

    [Theory]
    [InlineData(EncryptionAlgorithm.Xor)]
    [InlineData(EncryptionAlgorithm.Aes256)]
    public async Task ConstantEncryption_RuntimeDecryptsAllNumericTypes(EncryptionAlgorithm algorithm)
    {
        // Each numeric type exercises a distinct decrypt method; the long/float/double methods
        // previously emitted a stray leading array load (stack non-empty at ret -> InvalidProgramException),
        // and AES was never honored at runtime. This runs the obfuscated assembly to prove both are fixed.
        const int intValue = 123456;
        const long longValue = 9_876_543_210L;
        const float floatValue = 3.14159f;
        const double doubleValue = 2.718281828459045;

        var module = CreateTestModule();
        var type = CreateTestType(module, "Calc", isPublic: true);
        AddConstantReturningMethod(type, "GetInt", module.CorLibTypes.Int32, Instruction.CreateLdcI4(intValue));
        AddConstantReturningMethod(type, "GetLong", module.CorLibTypes.Int64, Instruction.Create(OpCodes.Ldc_I8, longValue));
        AddConstantReturningMethod(type, "GetFloat", module.CorLibTypes.Single, Instruction.Create(OpCodes.Ldc_R4, floatValue));
        AddConstantReturningMethod(type, "GetDouble", module.CorLibTypes.Double, Instruction.Create(OpCodes.Ldc_R8, doubleValue));

        var logger = new Mock<ILogger<ConstantEncryptionObfuscator>>();
        var obfuscator = new ConstantEncryptionObfuscator(logger.Object);
        var settings = new ObfySettings
        {
            Level = ObfuscationLevel.Custom,
            ConstantEncryption =
            {
                Enabled = true,
                Algorithm = algorithm,
                IntegerThreshold = 0,
                LongThreshold = 0,
                SkipCommonFloats = false,
                SkipCommonDoubles = false
            }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.ConstantsEncrypted.ShouldBe(4);

        var dir = Path.Combine(Path.GetTempPath(), $"obfy-const-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "TestAssembly.dll");
        try
        {
            module.Write(path);
            var alc = new AssemblyLoadContext($"rt-{Guid.NewGuid():N}", isCollectible: true);
            try
            {
                var asm = alc.LoadFromAssemblyPath(path);
                var calc = asm.GetType("TestNamespace.Calc");
                calc.ShouldNotBeNull();
                ((int)calc!.GetMethod("GetInt")!.Invoke(null, null)!).ShouldBe(intValue);
                ((long)calc.GetMethod("GetLong")!.Invoke(null, null)!).ShouldBe(longValue);
                ((float)calc.GetMethod("GetFloat")!.Invoke(null, null)!).ShouldBe(floatValue);
                ((double)calc.GetMethod("GetDouble")!.Invoke(null, null)!).ShouldBe(doubleValue);
            }
            finally
            {
                alc.Unload();
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task ConstantEncryption_EncryptsIntegerConstants()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        CreateMethodWithConstants(type, "TestMethod", 42, 100L, 3.14f, 2.718);

        var logger = new Mock<ILogger<ConstantEncryptionObfuscator>>();
        var obfuscator = new ConstantEncryptionObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            ConstantEncryption = { Enabled = true, Algorithm = EncryptionAlgorithm.Xor, IntegerThreshold = 2 }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        result.Statistics.ConstantsEncrypted.ShouldBeGreaterThan(0);

        // Verify decryptor type was injected
        var decryptorType = module.Types.FirstOrDefault(t => t.Name == "<ConstantDecryptor>");
        decryptorType.ShouldNotBeNull();
    }

    [Fact]
    public async Task ConstantEncryption_SkipsSmallIntegers()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");

        // Create method with small constants (0, 1, -1)
        var method = new MethodDefUser(
            "SmallConstants",
            MethodSig.CreateStatic(type.Module.CorLibTypes.Void),
            MethodImplAttributes.IL,
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody();
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_M1));
        body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        method.Body = body;
        type.Methods.Add(method);

        var logger = new Mock<ILogger<ConstantEncryptionObfuscator>>();
        var obfuscator = new ConstantEncryptionObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            ConstantEncryption = { Enabled = true, IntegerThreshold = 2 } // Skip |value| < 2
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        result.Statistics.ConstantsEncrypted.ShouldBe(0);

        // Verify original instructions preserved
        var hasZero = method.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldc_I4_0);
        hasZero.ShouldBeTrue();
    }

    [Fact]
    public async Task ConstantEncryption_SkipsCommonFloats()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");

        var method = new MethodDefUser(
            "CommonFloats",
            MethodSig.CreateStatic(type.Module.CorLibTypes.Void),
            MethodImplAttributes.IL,
            MethodAttributes.Private | MethodAttributes.Static);

        var body = new CilBody();
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_R4, 0.0f));
        body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_R4, 1.0f));
        body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        method.Body = body;
        type.Methods.Add(method);

        var logger = new Mock<ILogger<ConstantEncryptionObfuscator>>();
        var obfuscator = new ConstantEncryptionObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            ConstantEncryption =
            {
                Enabled = true,
                EncryptIntegers = false, // Disable to focus on floats
                EncryptLongs = false,
                EncryptFloats = true,
                EncryptDoubles = false,
                SkipCommonFloats = true
            }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        result.Statistics.ConstantsEncrypted.ShouldBe(0);
    }

    [Fact]
    public async Task ConstantEncryption_EncryptsExceptionHandlerMethods()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");

        var handled = new MethodDefUser(
            "Handled",
            MethodSig.CreateStatic(module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Private | MethodAttributes.Static);
        var tryStart = Instruction.CreateLdcI4(123456);
        var ret = Instruction.Create(OpCodes.Ret);
        var catchPop = Instruction.Create(OpCodes.Pop);
        var leaveTry = Instruction.Create(OpCodes.Leave, ret);
        var leaveCatch = Instruction.Create(OpCodes.Leave, ret);
        var ldcDefault = Instruction.CreateLdcI4(0);
        handled.Body = new CilBody();
        handled.Body.Instructions.Add(tryStart);
        handled.Body.Instructions.Add(leaveTry);
        handled.Body.Instructions.Add(catchPop);
        handled.Body.Instructions.Add(ldcDefault);
        handled.Body.Instructions.Add(leaveCatch);
        handled.Body.Instructions.Add(ret);
        handled.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            TryStart = tryStart,
            TryEnd = catchPop,
            HandlerStart = catchPop,
            HandlerEnd = ret,
            CatchType = module.CorLibTypes.Object.ToTypeDefOrRef()
        });
        type.Methods.Add(handled);

        var sibling = new MethodDefUser(
            "Plain",
            MethodSig.CreateStatic(module.CorLibTypes.Int32),
            MethodImplAttributes.IL,
            MethodAttributes.Private | MethodAttributes.Static);
        sibling.Body = new CilBody();
        sibling.Body.Instructions.Add(Instruction.CreateLdcI4(654321));
        sibling.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(sibling);

        var obfuscator = new ConstantEncryptionObfuscator(new Mock<ILogger<ConstantEncryptionObfuscator>>().Object);
        var settings = new ObfySettings
        {
            ConstantEncryption = { Enabled = true, IntegerThreshold = 0 }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.ConstantsEncrypted.ShouldBeGreaterThan(0);
        tryStart.GetLdcI4Value().ShouldNotBe(123456);
        // Stateless Xor pushes (encoded, maskedSalt) before calling DecryptInt32(int, int).
        handled.Body.Instructions[2].OpCode.ShouldBe(OpCodes.Call);
        handled.Body.HasExceptionHandlers.ShouldBeTrue();
    }

    [Fact]
    public async Task ConstantEncryption_InjectsDecryptorMethods()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        CreateMethodWithConstants(type, "TestMethod", 100, 200L, 3.14f, 2.718);

        var logger = new Mock<ILogger<ConstantEncryptionObfuscator>>();
        var obfuscator = new ConstantEncryptionObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            ConstantEncryption = { Enabled = true, IntegerThreshold = 0, LongThreshold = 0, SkipCommonFloats = false, SkipCommonDoubles = false }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        await obfuscator.ObfuscateAsync(context);

        // Assert
        var decryptorType = module.Types.First(t => t.Name == "<ConstantDecryptor>");
        decryptorType.FindMethod("DecryptInt32").ShouldNotBeNull();
        decryptorType.FindMethod("DecryptInt64").ShouldNotBeNull();
        decryptorType.FindMethod("DecryptSingle").ShouldNotBeNull();
        decryptorType.FindMethod("DecryptDouble").ShouldNotBeNull();
        decryptorType.FindMethod(".cctor").ShouldNotBeNull();
    }

    [Fact]
    public void ConstantEncryption_Properties_AreCorrect()
    {
        var logger = new Mock<ILogger<ConstantEncryptionObfuscator>>();
        var obfuscator = new ConstantEncryptionObfuscator(logger.Object);

        obfuscator.Name.ShouldBe("ConstantEncryption");
        obfuscator.Priority.ShouldBe(11);
        obfuscator.SupportsTargetType(TargetType.Assembly).ShouldBeTrue();
        obfuscator.SupportsTargetType(TargetType.SourceCode).ShouldBeFalse();
    }

    [Fact]
    public void ConstantEncryption_IsEnabled_RespectsSettings()
    {
        var logger = new Mock<ILogger<ConstantEncryptionObfuscator>>();
        var obfuscator = new ConstantEncryptionObfuscator(logger.Object);

        var enabledSettings = new ObfySettings { ConstantEncryption = { Enabled = true } };
        var disabledSettings = new ObfySettings { ConstantEncryption = { Enabled = false } };

        obfuscator.IsEnabled(enabledSettings).ShouldBeTrue();
        obfuscator.IsEnabled(disabledSettings).ShouldBeFalse();
    }

    [Fact]
    public async Task ConstantEncryption_DisabledTypesNotEncrypted()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        CreateMethodWithConstants(type, "TestMethod", 100, 200L, 3.14f, 2.718);

        var logger = new Mock<ILogger<ConstantEncryptionObfuscator>>();
        var obfuscator = new ConstantEncryptionObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            ConstantEncryption =
            {
                Enabled = true,
                EncryptIntegers = true,
                EncryptLongs = false, // Disabled
                EncryptFloats = false, // Disabled
                EncryptDoubles = false, // Disabled
                IntegerThreshold = 0
            }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert - Only integers should be encrypted
        result.Success.ShouldBeTrue();
        result.Statistics.ConstantsEncrypted.ShouldBe(1); // Only the int
    }

    [Fact]
    public async Task ConstantEncryption_EncryptsAllTypesWhenEnabled()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        CreateMethodWithConstants(type, "TestMethod", 100, 200L, 3.14f, 2.718);

        var logger = new Mock<ILogger<ConstantEncryptionObfuscator>>();
        var obfuscator = new ConstantEncryptionObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            ConstantEncryption =
            {
                Enabled = true,
                EncryptIntegers = true,
                EncryptLongs = true,
                EncryptFloats = true,
                EncryptDoubles = true,
                IntegerThreshold = 0,
                LongThreshold = 0,
                SkipCommonFloats = false,
                SkipCommonDoubles = false
            }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert - All 4 constants should be encrypted
        result.Success.ShouldBeTrue();
        result.Statistics.ConstantsEncrypted.ShouldBe(4);
    }

    #endregion

    #region AntiDecompilerObfuscator Tests

    [Fact]
    public async Task AntiDecompiler_InjectsSuppressIldasmAttribute()
    {
        // Arrange
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");

        var logger = new Mock<ILogger<AntiDecompilerObfuscator>>();
        var obfuscator = new AntiDecompilerObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            Protection = { AntiDecompiler = { Enabled = true, AddSuppressIldasmAttribute = true } }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        var suppressIldasm = module.Assembly.CustomAttributes
            .FirstOrDefault(a => a.TypeFullName == "System.Runtime.CompilerServices.SuppressIldasmAttribute");
        suppressIldasm.ShouldNotBeNull();
    }

    [Fact]
    public async Task AntiDecompiler_DoesNotDuplicateSuppressIldasmAttribute()
    {
        // Arrange
        var module = CreateTestModule();

        // Add existing SuppressIldasm attribute
        var attrType = new TypeRefUser(
            module,
            "System.Runtime.CompilerServices",
            "SuppressIldasmAttribute",
            module.CorLibTypes.AssemblyRef);
        var ctor = new MemberRefUser(
            module,
            ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void),
            attrType);
        var attr = new CustomAttribute(ctor);
        module.Assembly.CustomAttributes.Add(attr);

        var logger = new Mock<ILogger<AntiDecompilerObfuscator>>();
        var obfuscator = new AntiDecompilerObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            Protection = { AntiDecompiler = { Enabled = true, AddSuppressIldasmAttribute = true } }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        await obfuscator.ObfuscateAsync(context);

        // Assert - Should still only have one SuppressIldasm attribute
        var suppressIldasmCount = module.Assembly.CustomAttributes
            .Count(a => a.TypeFullName == "System.Runtime.CompilerServices.SuppressIldasmAttribute");
        suppressIldasmCount.ShouldBe(1);
    }

    [Fact]
    public async Task AntiDecompiler_InjectsJunkTypes()
    {
        // Arrange
        var module = CreateTestModule();

        var logger = new Mock<ILogger<AntiDecompilerObfuscator>>();
        var obfuscator = new AntiDecompilerObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            Protection = { AntiDecompiler = { Enabled = true, InjectJunkTypes = true, JunkTypeCount = 3 } }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        module.Types.Count(IsInjectedJunkType).ShouldBe(3);
        module.Types.ShouldContain(t => t.Name == AntiDecompilerObfuscator.ConfusedByAttributeName);
        module.Types.ShouldContain(t => t.Name == AntiDecompilerObfuscator.DotfuscatorAttributeName);
    }

    [Fact]
    public async Task AntiDecompiler_JunkTypesHaveMethods()
    {
        // Arrange
        var module = CreateTestModule();

        var logger = new Mock<ILogger<AntiDecompilerObfuscator>>();
        var obfuscator = new AntiDecompilerObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            Protection = { AntiDecompiler = { Enabled = true, InjectJunkTypes = true, JunkTypeCount = 1, JunkMethodsPerType = 5 } }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        await obfuscator.ObfuscateAsync(context);

        // Assert
        var junkType = module.Types.FirstOrDefault(IsInjectedJunkType);
        junkType.ShouldNotBeNull();
        junkType.Namespace.String.ShouldNotBe("Obfy.Internal");
        junkType.Methods.Count.ShouldBe(6);
    }

    [Fact]
    public async Task AntiDecompiler_JunkTypesHaveFields()
    {
        // Arrange
        var module = CreateTestModule();

        var logger = new Mock<ILogger<AntiDecompilerObfuscator>>();
        var obfuscator = new AntiDecompilerObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            Protection = { AntiDecompiler = { Enabled = true, InjectJunkTypes = true, JunkTypeCount = 1 } }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        await obfuscator.ObfuscateAsync(context);

        // Assert
        var junkType = module.Types.FirstOrDefault(IsInjectedJunkType);
        junkType.ShouldNotBeNull();
        junkType.Fields.Count.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task AntiDecompiler_JunkMethodsHaveValidIL()
    {
        // Arrange
        var module = CreateTestModule();

        var logger = new Mock<ILogger<AntiDecompilerObfuscator>>();
        var obfuscator = new AntiDecompilerObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            Protection = { AntiDecompiler = { Enabled = true, InjectJunkTypes = true, JunkTypeCount = 1, JunkMethodsPerType = 1 } }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        await obfuscator.ObfuscateAsync(context);

        // Assert
        var junkType = module.Types.First(IsInjectedJunkType);
        foreach (var method in junkType.Methods)
        {
            method.Body.ShouldNotBeNull();
            method.Body.Instructions.ShouldNotBeEmpty();
            // All methods should end with ret
            method.Body.Instructions.Last().OpCode.ShouldBe(OpCodes.Ret);
        }
    }

    [Fact]
    public void AntiDecompiler_Properties_AreCorrect()
    {
        var logger = new Mock<ILogger<AntiDecompilerObfuscator>>();
        var obfuscator = new AntiDecompilerObfuscator(logger.Object);

        obfuscator.Name.ShouldBe("AntiDecompiler");
        obfuscator.Priority.ShouldBe((int)ObfuscationPhase.AntiDecompiler);
        obfuscator.SupportsTargetType(TargetType.Assembly).ShouldBeTrue();
        obfuscator.SupportsTargetType(TargetType.SourceCode).ShouldBeFalse();
    }

    [Fact]
    public void AntiDecompiler_IsEnabled_RespectsSettings()
    {
        var logger = new Mock<ILogger<AntiDecompilerObfuscator>>();
        var obfuscator = new AntiDecompilerObfuscator(logger.Object);

        var enabledSettings = new ObfySettings { Protection = { AntiDecompiler = { Enabled = true } } };
        var disabledSettings = new ObfySettings { Protection = { AntiDecompiler = { Enabled = false } } };

        obfuscator.IsEnabled(enabledSettings).ShouldBeTrue();
        obfuscator.IsEnabled(disabledSettings).ShouldBeFalse();
    }

    [Fact]
    public async Task AntiDecompiler_SkipsWhenJunkTypesDisabled()
    {
        // Arrange
        var module = CreateTestModule();

        var logger = new Mock<ILogger<AntiDecompilerObfuscator>>();
        var obfuscator = new AntiDecompilerObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            Protection = { AntiDecompiler = { Enabled = true, InjectJunkTypes = false, AddSuppressIldasmAttribute = false, AddDecoyAttributes = false } }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        var initialTypeCount = module.Types.Count;

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        module.Types.Count.ShouldBe(initialTypeCount);
    }

    [Fact]
    public async Task AntiDecompiler_RespectsJunkTypeCount()
    {
        // Arrange
        var module = CreateTestModule();

        var logger = new Mock<ILogger<AntiDecompilerObfuscator>>();
        var obfuscator = new AntiDecompilerObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            Protection = { AntiDecompiler = { Enabled = true, InjectJunkTypes = true, JunkTypeCount = 10, AddSuppressIldasmAttribute = false } }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        result.Statistics.ProtectionsApplied.ShouldBe(12); // 10 junk + 2 decoys
        module.Types.Count(IsInjectedJunkType).ShouldBe(10);
        module.Types.ShouldContain(t => t.Name == AntiDecompilerObfuscator.ConfusedByAttributeName);
        module.Types.ShouldContain(t => t.Name == AntiDecompilerObfuscator.DotfuscatorAttributeName);
    }

    [Fact]
    public async Task AntiDecompiler_ReportsCorrectStatistics()
    {
        // Arrange
        var module = CreateTestModule();

        var logger = new Mock<ILogger<AntiDecompilerObfuscator>>();
        var obfuscator = new AntiDecompilerObfuscator(logger.Object);

        var settings = new ObfySettings
        {
            Protection = { AntiDecompiler = { Enabled = true, InjectJunkTypes = true, JunkTypeCount = 5, AddSuppressIldasmAttribute = true } }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        // Act
        var result = await obfuscator.ObfuscateAsync(context);

        // Assert
        result.Success.ShouldBeTrue();
        // 5 junk types + 1 SuppressIldasm + 2 decoy attributes
        result.Statistics.ProtectionsApplied.ShouldBe(8);
    }

    #endregion

    #region Coverage and hardening

    [Fact]
    public async Task StringEncryption_EncryptsCompilerGeneratedMethods()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        var method = CreateMethodWithString(type, "<GetMessage>b__0", "LambdaCapturedSecret");

        var obfuscator = new StringEncryptionObfuscator(new Mock<ILogger<StringEncryptionObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            StringEncryption = { Enabled = true, MinStringLength = 3 }
        });

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.StringsEncrypted.ShouldBe(1);
        method.Body.Instructions.ShouldNotContain(i =>
            i.OpCode == OpCodes.Ldstr && (string)i.Operand! == "LambdaCapturedSecret");
    }

    [Fact]
    public async Task StringEncryption_HonorsEncryptConstantStringsOff()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        CreateMethodWithString(type, "GetMessage", "LeaveThisPlain");

        var obfuscator = new StringEncryptionObfuscator(new Mock<ILogger<StringEncryptionObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            StringEncryption = { Enabled = true, EncryptConstantStrings = false, MinStringLength = 3 }
        });

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.StringsEncrypted.ShouldBe(0);
    }

    [Fact]
    public async Task SymbolRenaming_RenamesPropertyAccessorsWithProperty()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        var property = CreateTestProperty(type, "PrivateProperty", isPublic: false);

        var obfuscator = new SymbolRenamingObfuscator(new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameProperties = true, Mode = NamingMode.Sequential }
        });

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        property.Name.String.ShouldNotBe("PrivateProperty");
        property.GetMethod.Name.String.ShouldBe("get_" + property.Name.String);
    }

    [Fact]
    public async Task SymbolRenaming_RenamesEventsAndAccessors()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        var handler = new TypeRefUser(module, "System", "EventHandler", module.CorLibTypes.AssemblyRef);
        var add = new MethodDefUser("add_Changed", MethodSig.CreateInstance(module.CorLibTypes.Void, new ClassSig(handler)),
            MethodAttributes.Private | MethodAttributes.SpecialName | MethodAttributes.HideBySig);
        add.Body = new CilBody();
        add.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(add);
        var evt = new EventDefUser("Changed", handler);
        evt.AddMethod = add;
        type.Events.Add(evt);

        var obfuscator = new SymbolRenamingObfuscator(new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameEvents = true, Mode = NamingMode.Sequential }
        });

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.EventsRenamed.ShouldBe(1);
        evt.Name.String.ShouldNotBe("Changed");
        add.Name.String.ShouldBe("add_" + evt.Name.String);
    }

    [Fact]
    public async Task SymbolRenaming_RenamesNamespaces()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Hidden", isPublic: false);

        var obfuscator = new SymbolRenamingObfuscator(new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameNamespaces = true, Mode = NamingMode.Sequential }
        });

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.NamespacesRenamed.ShouldBe(1);
        type.Namespace.String.ShouldNotBe("TestNamespace");
    }

    [Fact]
    public async Task SymbolRenaming_HonorsMethodExclusions()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        var kept = CreateTestMethod(type, "KeepMe");
        var renamed = CreateTestMethod(type, "HideMe");

        var obfuscator = new SymbolRenamingObfuscator(new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameMethods = true, Mode = NamingMode.Sequential },
            Exclusions = { Methods = { "KeepMe" } }
        });

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        kept.Name.String.ShouldBe("KeepMe");
        renamed.Name.String.ShouldNotBe("HideMe");
    }

    [Fact]
    public async Task SymbolRenaming_SkipsJsonPropertyNameMembersByDefault()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Dto");
        var kept = CreateTestProperty(type, "Title");
        var renamed = CreateTestProperty(type, "InternalNote");
        var attrType = new TypeRefUser(module, "System.Text.Json.Serialization", "JsonPropertyNameAttribute",
            module.CorLibTypes.AssemblyRef);
        kept.CustomAttributes.Add(new CustomAttribute(new MemberRefUser(
            module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String), attrType),
            new CAArgument[] { new(module.CorLibTypes.String, "title") }));

        var obfuscator = new SymbolRenamingObfuscator(new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameProperties = true, Mode = NamingMode.Sequential }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        kept.Name.String.ShouldBe("Title");
        renamed.Name.String.ShouldNotBe("InternalNote");
    }

    [Fact]
    public async Task SymbolRenaming_SkipsComVisibleTrueTypes()
    {
        var module = CreateTestModule();
        var visible = CreateTestType(module, "ComApi");
        var hidden = CreateTestType(module, "Internal");
        var com = new TypeRefUser(module, "System.Runtime.InteropServices", "ComVisibleAttribute",
            module.CorLibTypes.AssemblyRef);
        var ctor = new MemberRefUser(module, ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.Boolean), com);
        var attr = new CustomAttribute(ctor);
        attr.ConstructorArguments.Add(new CAArgument(module.CorLibTypes.Boolean, true));
        visible.CustomAttributes.Add(attr);

        var obfuscator = new SymbolRenamingObfuscator(new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameTypes = true, Mode = NamingMode.Sequential }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        visible.Name.String.ShouldBe("ComApi");
        hidden.Name.String.ShouldNotBe("Internal");
    }

    [Fact]
    public async Task SymbolRenaming_PreserveXaml_KeepsViewModelPublicProperties()
    {
        var module = CreateTestModule();
        var vm = CreateTestType(module, "MainViewModel");
        var bindable = CreateTestProperty(vm, "Title", isPublic: true);
        var secret = CreateTestField(vm, "_scratch");

        var obfuscator = new SymbolRenamingObfuscator(new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            SymbolRenaming =
            {
                Enabled = true,
                RenameProperties = true,
                RenameFields = true,
                PreserveXaml = true,
                Mode = NamingMode.Sequential
            }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        bindable.Name.String.ShouldBe("Title");
        secret.Name.String.ShouldNotBe("_scratch");
        context.Warnings.ShouldNotContain(w => w.Contains("preserveXaml", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SymbolRenaming_PreserveXaml_WarnsWhenTheAssemblyHasNoBindableType()
    {
        var module = CreateTestModule();
        CreateTestType(module, "Customer");

        var obfuscator = new SymbolRenamingObfuscator(new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            SymbolRenaming = { Enabled = true, PreserveXaml = true, Mode = NamingMode.Sequential }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        SymbolRenamingObfuscator.NoXamlBindableTypes.ShouldBe(
            "preserveXaml is enabled but no ViewModel/View/DependencyObject types were detected. " +
            "Public properties on XAML types may have been renamed. Name view-models *ViewModel / *View, " +
            "or ensure WPF/WinUI assemblies are resolvable.");
        context.Warnings.ShouldContain(SymbolRenamingObfuscator.NoXamlBindableTypes);
        context.Warnings.ShouldNotContain(SymbolRenamingObfuscator.ClosedSetNoXamlBindableTypes);
    }

    [Fact]
    public async Task SymbolRenaming_HonorsObfuscationExcludeAttribute()
    {
        var module = CreateTestModule();
        var kept = CreateTestType(module, "License");
        var renamed = CreateTestType(module, "Hidden");
        AddObfuscationAttribute(kept, exclude: true);

        var obfuscator = new SymbolRenamingObfuscator(new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameTypes = true, Mode = NamingMode.Sequential }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        kept.Name.String.ShouldBe("License");
        renamed.Name.String.ShouldNotBe("Hidden");
    }

    [Fact]
    public async Task StringEncryption_HonorsObfuscationFeatureStrings()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Secrets");
        var skipped = CreateMethodWithString(type, "KeepPlain", "KeepThisSecretString");
        var encrypted = CreateMethodWithString(type, "HideMe", "EncryptThisSecretString");
        AddObfuscationAttribute(skipped, exclude: true, feature: "strings");

        var obfuscator = new StringEncryptionObfuscator(new Mock<ILogger<StringEncryptionObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            StringEncryption = { Enabled = true, MinStringLength = 3 }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        skipped.Body.Instructions.ShouldContain(i =>
            i.OpCode == OpCodes.Ldstr && (string)i.Operand! == "KeepThisSecretString");
        encrypted.Body.Instructions.ShouldNotContain(i =>
            i.OpCode == OpCodes.Ldstr && (string)i.Operand! == "EncryptThisSecretString");
    }

    [Fact]
    public async Task SymbolRenaming_HonorsInclusionTypes()
    {
        var module = CreateTestModule();
        var included = CreateTestType(module, "OnlyThis");
        var other = CreateTestType(module, "LeaveMe");

        var obfuscator = new SymbolRenamingObfuscator(new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameTypes = true, Mode = NamingMode.Sequential },
            Inclusions = { Types = { "OnlyThis" } }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        included.Name.String.ShouldNotBe("OnlyThis");
        other.Name.String.ShouldBe("LeaveMe");
    }

    [Fact]
    public async Task SymbolRenaming_IgnoresUnknownObfuscationFeature()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Widget");
        AddObfuscationAttribute(type, exclude: true, feature: "virtualization");

        var obfuscator = new SymbolRenamingObfuscator(new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameTypes = true, Mode = NamingMode.Sequential }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        type.Name.String.ShouldNotBe("Widget");
    }

    private static void AddObfuscationAttribute(
        IHasCustomAttribute target,
        bool exclude,
        string? feature = null,
        bool? applyToMembers = null)
    {
        var module = target switch
        {
            TypeDef t => t.Module,
            IMemberDef m => m.Module,
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };
        var attrType = new TypeRefUser(module, "System.Reflection", "ObfuscationAttribute", module.CorLibTypes.AssemblyRef);
        var ctor = new MemberRefUser(module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void), attrType);
        var attr = new CustomAttribute(ctor);
        attr.NamedArguments.Add(new CANamedArgument(
            false, module.CorLibTypes.Boolean, "Exclude", new CAArgument(module.CorLibTypes.Boolean, exclude)));
        if (feature != null)
            attr.NamedArguments.Add(new CANamedArgument(
                false, module.CorLibTypes.String, "Feature", new CAArgument(module.CorLibTypes.String, feature)));
        if (applyToMembers.HasValue)
            attr.NamedArguments.Add(new CANamedArgument(
                false, module.CorLibTypes.Boolean, "ApplyToMembers",
                new CAArgument(module.CorLibTypes.Boolean, applyToMembers.Value)));
        target.CustomAttributes.Add(attr);
    }

    [Fact]
    public async Task SymbolRenaming_ApplyToMembersFalse_RenamesMembersButNotType()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "License");
        var helper = CreateMethodWithString(type, "Helper", "x");
        AddObfuscationAttribute(type, exclude: true, applyToMembers: false);

        var obfuscator = new SymbolRenamingObfuscator(new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameTypes = true, RenameMethods = true, Mode = NamingMode.Sequential }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        type.Name.String.ShouldBe("License");
        helper.Name.String.ShouldNotBe("Helper");
    }

    [Fact]
    public async Task SymbolRenaming_HonorsMethodLevelObfuscationExclude()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "C");
        var keep = CreateMethodWithString(type, "Keep", "a");
        var hide = CreateMethodWithString(type, "Hide", "b");
        AddObfuscationAttribute(keep, exclude: true);

        var obfuscator = new SymbolRenamingObfuscator(new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameMethods = true, Mode = NamingMode.Sequential }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        keep.Name.String.ShouldBe("Keep");
        hide.Name.String.ShouldNotBe("Hide");
    }

    [Fact]
    public async Task SymbolRenaming_HonorsPropertyAndEventObfuscationExclude()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "C");
        var keptProp = CreateTestProperty(type, "Title");
        var renamedProp = CreateTestProperty(type, "Scratch");
        AddObfuscationAttribute(keptProp, exclude: true);

        var handler = new TypeRefUser(module, "System", "EventHandler", module.CorLibTypes.AssemblyRef);
        var add = new MethodDefUser("add_Changed", MethodSig.CreateInstance(module.CorLibTypes.Void, new ClassSig(handler)),
            MethodAttributes.Private | MethodAttributes.SpecialName | MethodAttributes.HideBySig);
        add.Body = new CilBody();
        add.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(add);
        var evt = new EventDefUser("Changed", handler);
        evt.AddMethod = add;
        type.Events.Add(evt);
        AddObfuscationAttribute(evt, exclude: true);

        var obfuscator = new SymbolRenamingObfuscator(new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            SymbolRenaming =
            {
                Enabled = true,
                RenameProperties = true,
                RenameEvents = true,
                Mode = NamingMode.Sequential
            }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        keptProp.Name.String.ShouldBe("Title");
        renamedProp.Name.String.ShouldNotBe("Scratch");
        evt.Name.String.ShouldBe("Changed");
    }

    [Fact]
    public async Task SymbolRenaming_HonorsInclusionMethods()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "C");
        var onlyThis = CreateMethodWithString(type, "OnlyThis", "a");
        var leaveMe = CreateMethodWithString(type, "LeaveMe", "b");

        var obfuscator = new SymbolRenamingObfuscator(new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameMethods = true, RenameTypes = true, Mode = NamingMode.Sequential },
            Inclusions = { Methods = { "OnlyThis" } }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        onlyThis.Name.String.ShouldNotBe("OnlyThis");
        leaveMe.Name.String.ShouldBe("LeaveMe");
        type.Name.String.ShouldBe("C");
    }

    [Fact]
    public async Task StringEncryption_HonorsInclusionMethods()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "C");
        var onlyThis = CreateMethodWithString(type, "OnlyThis", "EncryptThisSecretString");
        var leaveMe = CreateMethodWithString(type, "LeaveMe", "KeepThisSecretString");

        var obfuscator = new StringEncryptionObfuscator(new Mock<ILogger<StringEncryptionObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            StringEncryption = { Enabled = true, MinStringLength = 3 },
            Inclusions = { Methods = { "OnlyThis" } }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        onlyThis.Body.Instructions.ShouldNotContain(i =>
            i.OpCode == OpCodes.Ldstr && (string)i.Operand! == "EncryptThisSecretString");
        leaveMe.Body.Instructions.ShouldContain(i =>
            i.OpCode == OpCodes.Ldstr && (string)i.Operand! == "KeepThisSecretString");
    }

    [Fact]
    public async Task SymbolRenaming_FeatureStringsDoesNotKeepTypeName()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Dto");
        AddObfuscationAttribute(type, exclude: true, feature: "strings");

        var obfuscator = new SymbolRenamingObfuscator(new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameTypes = true, Mode = NamingMode.Sequential }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        type.Name.String.ShouldNotBe("Dto");
    }

    [Fact]
    public async Task SymbolRenaming_UnknownFeature_EmitsWarning()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Widget");
        AddObfuscationAttribute(type, exclude: true, feature: "not-a-real-feature");

        var obfuscator = new SymbolRenamingObfuscator(new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameTypes = true, Mode = NamingMode.Sequential }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        type.Name.String.ShouldNotBe("Widget");
        context.Warnings.ShouldContain(w => w.Contains("not-a-real-feature"));
    }

    [Fact]
    public async Task SymbolRenaming_SkipsComVisibleTrueEvents()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "C");
        var handler = new TypeRefUser(module, "System", "EventHandler", module.CorLibTypes.AssemblyRef);
        var add = new MethodDefUser("add_Changed", MethodSig.CreateInstance(module.CorLibTypes.Void, new ClassSig(handler)),
            MethodAttributes.Private | MethodAttributes.SpecialName | MethodAttributes.HideBySig);
        add.Body = new CilBody();
        add.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(add);
        var evt = new EventDefUser("Changed", handler);
        evt.AddMethod = add;
        type.Events.Add(evt);

        var com = new TypeRefUser(module, "System.Runtime.InteropServices", "ComVisibleAttribute",
            module.CorLibTypes.AssemblyRef);
        var ctor = new MemberRefUser(module, ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.Boolean), com);
        var attr = new CustomAttribute(ctor);
        attr.ConstructorArguments.Add(new CAArgument(module.CorLibTypes.Boolean, true));
        evt.CustomAttributes.Add(attr);

        var obfuscator = new SymbolRenamingObfuscator(new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            SymbolRenaming = { Enabled = true, RenameEvents = true, Mode = NamingMode.Sequential }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        evt.Name.String.ShouldBe("Changed");
    }

    [Fact]
    public async Task ControlFlow_FlattensBranchedMethods()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        var method = new MethodDefUser("Branchy", MethodSig.CreateStatic(module.CorLibTypes.Int32),
            MethodImplAttributes.IL, MethodAttributes.Private | MethodAttributes.Static);
        var body = new CilBody { InitLocals = true };
        var local = new Local(module.CorLibTypes.Int32);
        body.Variables.Add(local);
        var elseLabel = Instruction.Create(OpCodes.Ldc_I4_3);
        var endLabel = Instruction.Create(OpCodes.Ldloc, local);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, local));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldloc, local));
        body.Instructions.Add(Instruction.Create(OpCodes.Brfalse, elseLabel));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_2));
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, local));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, endLabel));
        body.Instructions.Add(elseLabel);
        body.Instructions.Add(Instruction.Create(OpCodes.Stloc, local));
        body.Instructions.Add(endLabel);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.UpdateInstructionOffsets();
        method.Body = body;
        type.Methods.Add(method);

        var obfuscator = new ControlFlowObfuscator(new Mock<ILogger<ControlFlowObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Switch, Intensity = 100 }
        });

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.MethodsControlFlowObfuscated.ShouldBe(1);
        method.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Beq || i.OpCode == OpCodes.Switch);
    }

    [Fact]
    public async Task AntiDump_InjectsWipeAtModuleInitializer()
    {
        var module = CreateTestModule();
        var obfuscator = new AntiDumpObfuscator(new Mock<ILogger<AntiDumpObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { AntiDump = true } });

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.ProtectionsApplied.ShouldBe(1);
        var dumpType = module.Types.First(t => t.Name == "<AntiDump>");
        dumpType.FindMethod("Wipe").ShouldNotBeNull();
        var cctor = module.GlobalType.FindMethod(".cctor");
        cctor.ShouldNotBeNull();
        cctor!.Body.Instructions[0].OpCode.ShouldBe(OpCodes.Call);
        ((IMethod)cctor.Body.Instructions[0].Operand!).Name.String.ShouldBe("Wipe");
    }

    [Fact]
    public async Task ReferenceProxy_RewritesCallSites()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Calc");
        var target = CreateTestMethod(type, "Add");
        target.Body.Instructions.Clear();
        target.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        var caller = CreateTestMethod(type, "Run");
        caller.Body.Instructions.Clear();
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Call, target));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        var obfuscator = new ReferenceProxyObfuscator(new Mock<ILogger<ReferenceProxyObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { ReferenceProxy = true } });

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.ProtectionsApplied.ShouldBeGreaterThan(0);
        var called = (IMethod)caller.Body.Instructions[0].Operand;
        called.DeclaringType.Name.String.ShouldBe("<RefProxy>");
        var proxy = called.ResolveMethodDef();
        proxy.ShouldNotBeNull();
        proxy!.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Calli);
        proxy.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Ldftn);
    }

    [Fact]
    public async Task ReferenceProxy_DoesNotProxyExternalCallsByDefault()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Calc");
        var getLength = new MemberRefUser(module, "get_Length",
            MethodSig.CreateInstance(module.CorLibTypes.Int32), module.CorLibTypes.String.TypeDefOrRef);
        var caller = CreateTestMethod(type, "Run");
        caller.Body.Instructions.Clear();
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, "ab"));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getLength));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        var obfuscator = new ReferenceProxyObfuscator(new Mock<ILogger<ReferenceProxyObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { ReferenceProxy = true } });
        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();

        var callInstr = caller.Body.Instructions.Single(i => i.OpCode == OpCodes.Callvirt);
        var called = (IMethod)callInstr.Operand;
        called.Name.String.ShouldBe("get_Length");
    }

    [Fact]
    public async Task ReferenceProxy_ProxiesExternalCallsWhenEnabled()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Calc");
        var isNullOrEmpty = new MemberRefUser(module, "IsNullOrEmpty",
            MethodSig.CreateStatic(module.CorLibTypes.Boolean, module.CorLibTypes.String),
            module.CorLibTypes.String.TypeDefOrRef);
        var caller = CreateTestMethod(type, "Run");
        caller.MethodSig.RetType = module.CorLibTypes.Boolean;
        caller.Body.Instructions.Clear();
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, "ab"));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Call, isNullOrEmpty));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        var obfuscator = new ReferenceProxyObfuscator(new Mock<ILogger<ReferenceProxyObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Protection = { ReferenceProxy = true, ProxyExternalCalls = true }
        });
        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();

        var callInstr = caller.Body.Instructions.Single(i => i.OpCode == OpCodes.Call);
        var called = (IMethod)callInstr.Operand;
        called.DeclaringType.Name.String.ShouldStartWith("<RefProxy");
        var proxy = called.ResolveMethodDef();
        proxy.ShouldNotBeNull();
        proxy!.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Calli);
        proxy.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Ldftn);
        proxy.DeclaringType!.FindStaticConstructor().ShouldBeNull();
    }

    [Fact]
    public async Task ReferenceProxy_SkipsConstrainedExternalCalls()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Calc");
        var idisposable = new TypeRefUser(module, "System", "IDisposable", module.CorLibTypes.AssemblyRef);
        var dispose = new MemberRefUser(module, "Dispose",
            MethodSig.CreateInstance(module.CorLibTypes.Void), idisposable);
        var caller = CreateTestMethod(type, "Run");
        caller.Body.Instructions.Clear();
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Constrained, module.CorLibTypes.Int32.TypeDefOrRef));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, dispose));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        var obfuscator = new ReferenceProxyObfuscator(new Mock<ILogger<ReferenceProxyObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Protection = { ReferenceProxy = true, ProxyExternalCalls = true }
        });
        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();

        var called = (IMethod)caller.Body.Instructions[2].Operand;
        called.Name.String.ShouldBe("Dispose");
        called.DeclaringType.Name.String.ShouldBe("IDisposable");
    }

    [Fact]
    public async Task ReferenceProxy_DoesNotProxyInterlocked()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Calc");
        var interlocked = new TypeRefUser(module, "System.Threading", "Interlocked", module.CorLibTypes.AssemblyRef);
        var compareExchange = new MemberRefUser(module, "CompareExchange",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.Int32, module.CorLibTypes.Int32),
            interlocked);
        var caller = CreateTestMethod(type, "Run");
        caller.Body.Instructions.Clear();
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Call, compareExchange));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Pop));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        var obfuscator = new ReferenceProxyObfuscator(new Mock<ILogger<ReferenceProxyObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Protection = { ReferenceProxy = true, ProxyExternalCalls = true }
        });
        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();

        var called = (IMethod)caller.Body.Instructions[2].Operand;
        called.Name.String.ShouldBe("CompareExchange");
        called.DeclaringType.Name.String.ShouldBe("Interlocked");
    }

    [Fact]
    public async Task ReferenceProxy_DoesNotProxyGenericInstantiatedExternalCalls()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Calc");
        var listType = new TypeRefUser(module, "System.Collections.Generic", "List`1", module.CorLibTypes.AssemblyRef);
        var listInt = new TypeSpecUser(new GenericInstSig(new ClassSig(listType), module.CorLibTypes.Int32));
        var add = new MemberRefUser(module, "Add",
            MethodSig.CreateInstance(module.CorLibTypes.Void, new GenericVar(0)), listInt);
        var caller = CreateTestMethod(type, "Run");
        caller.Body.Instructions.Clear();
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, add));
        caller.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        var obfuscator = new ReferenceProxyObfuscator(new Mock<ILogger<ReferenceProxyObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Protection = { ReferenceProxy = true, ProxyExternalCalls = true }
        });
        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();

        var called = (IMethod)caller.Body.Instructions[2].Operand;
        called.Name.String.ShouldBe("Add");
    }

    [Fact]
    public async Task StringEncryption_EncryptsCompilerGeneratedTypes()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "<>c");
        var attrType = module.CorLibTypes.GetTypeRef("System.Runtime.CompilerServices", "CompilerGeneratedAttribute");
        type.CustomAttributes.Add(new CustomAttribute(new MemberRefUser(
            module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void), attrType)));
        var method = CreateMethodWithString(type, "MoveNext", "AsyncCapturedSecret");

        var obfuscator = new StringEncryptionObfuscator(new Mock<ILogger<StringEncryptionObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            StringEncryption = { Enabled = true, MinStringLength = 3 }
        });

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.StringsEncrypted.ShouldBe(1);
        method.Body.Instructions.ShouldNotContain(i =>
            i.OpCode == OpCodes.Ldstr && (string)i.Operand! == "AsyncCapturedSecret");
    }

    [Fact]
    public async Task StringEncryption_ResourceHookLeavesShortStringsReadable()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Strings", isPublic: true);
        var rmType = new TypeRefUser(module, "System.Resources", "ResourceManager", module.CorLibTypes.AssemblyRef);
        var getString = new MemberRefUser(module, "GetString",
            MethodSig.CreateInstance(module.CorLibTypes.String, module.CorLibTypes.String), rmType);

        var method = new MethodDefUser(
            "Read",
            MethodSig.CreateStatic(module.CorLibTypes.String, new ClassSig(rmType), module.CorLibTypes.String),
            MethodImplAttributes.IL,
            MethodAttributes.Public | MethodAttributes.Static);
        var body = new CilBody();
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_1));
        body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, getString));
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        method.Body = body;
        type.Methods.Add(method);

        using var output = new MemoryStream();
        using (var writer = new System.Resources.ResourceWriter(output))
        {
            writer.AddResource("short", "Hi");
            writer.AddResource("long", "LongEnoughSecret");
            writer.Generate();
        }

        module.Resources.Add(new EmbeddedResource("TestNamespace.Strings.resources", output.ToArray()));

        var obfuscator = new StringEncryptionObfuscator(new Mock<ILogger<StringEncryptionObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            StringEncryption = { Enabled = true, EncryptResourceStrings = true, MinStringLength = 3 }
        });

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.StringsEncrypted.ShouldBeGreaterThan(0);

        var resource = module.Resources.OfType<EmbeddedResource>()
            .First(r => r.Name.String.EndsWith(".resources", StringComparison.OrdinalIgnoreCase));
        using var input = new MemoryStream(resource.CreateReader().ToArray());
        using var reader = new System.Resources.ResourceReader(input);
        var values = new Dictionary<string, string>();
        var enumerator = reader.GetEnumerator();
        while (enumerator.MoveNext())
            values[enumerator.Key.ToString()!] = (string)enumerator.Value!;

        values["short"].ShouldBe("Hi");
        values["long"].ShouldNotBe("LongEnoughSecret");
        values["long"][0].ShouldBe('\u0001');

        var hookCall = method.Body.Instructions.First(i => i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt);
        ((IMethod)hookCall.Operand).Name.String.ShouldBe("Ds");
    }

    [Fact]
    public async Task StringEncryption_UnreadableResource_DoesNotFailTheRun()
    {
        var module = CreateTestModule();
        using var output = new MemoryStream();
        using (var writer = new System.Resources.ResourceWriter(output))
        {
            writer.AddResource("keep", "KeepMePlain");
            writer.Generate();
        }

        // A different reader type makes ResourceReader throw NotSupportedException.
        var original = output.ToArray();
        var marker = System.Text.Encoding.UTF8.GetBytes("System.Resources.ResourceReader");
        var index = original.AsSpan().IndexOf(marker);
        index.ShouldBeGreaterThanOrEqualTo(0);
        original[index + marker.Length - 1] = (byte)'X';
        module.Resources.Add(new EmbeddedResource("App.Form.resources", original));

        var obfuscator = new StringEncryptionObfuscator(new Mock<ILogger<StringEncryptionObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            StringEncryption = { Enabled = true, EncryptResourceStrings = true, MinStringLength = 3 }
        });

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue(result.ErrorMessage);

        var resource = module.Resources.OfType<EmbeddedResource>().Single();
        resource.CreateReader().ToArray().ShouldBe(original);
        context.SkippedItems.ShouldContain(item => item.ItemName == "App.Form.resources");
    }

    [Fact]
    public async Task AntiDump_WipeTouchesMoreThanChecksum()
    {
        var module = CreateTestModule();
        var obfuscator = new AntiDumpObfuscator(new Mock<ILogger<AntiDumpObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { AntiDump = true } });

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();

        var wipe = module.Types.First(t => t.Name == "<AntiDump>").FindMethod("Wipe")!;
        var writeCount = wipe.Body.Instructions.Count(i =>
            i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "WriteInt32");
        writeCount.ShouldBeGreaterThan(1);
        var dump = module.Types.First(t => t.Name == "<AntiDump>");
        dump.FindMethod("NeutralizeDumpers").ShouldNotBeNull();
        dump.FindMethod("GetProcAddress").ShouldNotBeNull();
        dump.FindMethod("Wipe")!.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "NeutralizeDumpers").ShouldBeTrue();

        var neutralize = dump.FindMethod("NeutralizeDumpers")!;
        InlineStringTestHelper.AssertZeroLdstrInType(dump);
        var decoded = InlineStringTestHelper.GetDecodedStrings(neutralize);
        decoded.ShouldContain("dbghelp.dll");
        decoded.ShouldContain("MiniDumpWriteDump");
        neutralize.Body.Instructions.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == 0x00C3C031).ShouldBeTrue();
        neutralize.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldc_I8 && i.Operand is long v && v == 0x001CC2C031L).ShouldBeTrue();
        neutralize.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldc_I8 && i.Operand is long v && v == unchecked((long)0xD65F03C052800000UL)).ShouldBeTrue();
        neutralize.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "WriteInt32").ShouldBeTrue();
        neutralize.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "WriteInt64").ShouldBeTrue();
        neutralize.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "FlushInstructionCache").ShouldBeTrue();
        neutralize.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "VirtualProtect").ShouldBeTrue();
        neutralize.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "LoadLibraryExW").ShouldBeTrue();
        neutralize.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "GetModuleHandleW").ShouldBeTrue();
        neutralize.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "get_ProcessArchitecture").ShouldBeTrue();
        neutralize.Body.Instructions.Any(i =>
            i.IsLdcI4() && i.GetLdcI4Value() == (int)Architecture.X86).ShouldBeTrue();
        neutralize.Body.Instructions.Any(i =>
            i.IsLdcI4() && i.GetLdcI4Value() == (int)Architecture.X64).ShouldBeTrue();
        neutralize.Body.Instructions.Any(i =>
            i.IsLdcI4() && i.GetLdcI4Value() == (int)Architecture.Arm64).ShouldBeTrue();
        neutralize.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Brfalse && i.Operand is Instruction).ShouldBeTrue();

        wipe.Body.ExceptionHandlers.Count.ShouldBe(3);
        wipe.Body.ExceptionHandlers.ShouldAllBe(h =>
            h.HandlerType == ExceptionHandlerType.Catch && h.CatchType.FullName == "System.Object");
        wipe.Body.Instructions.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == 64).ShouldBeTrue();
        wipe.Body.Instructions.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == 0xC00).ShouldBeTrue();

        var charset = PInvokeAttributes.CharSetMask;
        (dump.FindMethod("GetModuleHandleW")!.ImplMap!.Attributes & charset).ShouldBe(PInvokeAttributes.CharSetUnicode);
        (dump.FindMethod("LoadLibraryExW")!.ImplMap!.Attributes & charset).ShouldBe(PInvokeAttributes.CharSetUnicode);
        (dump.FindMethod("GetProcAddress")!.ImplMap!.Attributes & charset).ShouldBe(PInvokeAttributes.CharSetAnsi);

        wipe.Body.Instructions.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == 0x20B).ShouldBeFalse();
        InlineStringTestHelper.FindSplitInt32XorIndex(wipe.Body.Instructions, 0x20B).ShouldBeGreaterThan(0);
        wipe.Body.Instructions.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == 96).ShouldBeTrue();
        wipe.Body.Instructions.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == 112).ShouldBeTrue();
        context.Warnings.ShouldContain(w => w.Contains("Windows-only", StringComparison.OrdinalIgnoreCase));
        context.Warnings.ShouldContain(w =>
            w.Contains("X86/X64/ARM64", StringComparison.OrdinalIgnoreCase));
        context.Warnings.ShouldNotContain(w =>
            w.Contains("ARM64 is not patched", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AntiDump_WipeSelectsPe32PlusDirectoryBaseFromMagic()
    {
        var module = CreateTestModule();
        var obfuscator = new AntiDumpObfuscator(new Mock<ILogger<AntiDumpObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { AntiDump = true } });
        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();

        var wipe = module.Types.First(t => t.Name == "<AntiDump>").FindMethod("Wipe")!;
        var ins = wipe.Body.Instructions.ToList();
        ins.Any(i => i.IsLdcI4() && i.GetLdcI4Value() == 0x20B).ShouldBeFalse();
        var magicXorIdx = InlineStringTestHelper.FindSplitInt32XorIndex(ins, 0x20B);
        magicXorIdx.ShouldBeGreaterThan(1);
        ins[magicXorIdx + 1].OpCode.ShouldBe(OpCodes.Bne_Un);

        var before = ins.Take(magicXorIdx - 2).ToList();
        var ldc96Idx = before.FindLastIndex(i => i.IsLdcI4() && i.GetLdcI4Value() == 96);
        ldc96Idx.ShouldBeGreaterThanOrEqualTo(0);
        before[ldc96Idx + 1].OpCode.ShouldBe(OpCodes.Stloc);

        var ldc112Idx = ins.FindIndex(magicXorIdx + 2, i => i.IsLdcI4() && i.GetLdcI4Value() == 112);
        ldc112Idx.ShouldBeGreaterThan(magicXorIdx);
        ins[ldc112Idx + 1].OpCode.ShouldBe(OpCodes.Stloc);

        ins.ShouldContain(i => i.IsLdcI4() && i.GetLdcI4Value() == 88);
        foreach (var offset in new[] { 8, 12, 48 })
            ins.ShouldContain(i => i.IsLdcI4() && i.GetLdcI4Value() == offset);
    }

    [Fact]
    public async Task AntiDump_NeutralizeDumpersRunsAfterPeWipeTry()
    {
        var module = CreateTestModule();
        var obfuscator = new AntiDumpObfuscator(new Mock<ILogger<AntiDumpObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { AntiDump = true } });
        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();

        var wipe = module.Types.First(t => t.Name == "<AntiDump>").FindMethod("Wipe")!;
        wipe.Body.ExceptionHandlers.Count.ShouldBe(3);

        var neutralizeIdx = wipe.Body.Instructions
            .Select((instruction, i) => (instruction, i))
            .First(t => t.instruction.OpCode == OpCodes.Call &&
                        t.instruction.Operand is IMethod m && m.Name == "NeutralizeDumpers").i;
        var hardenIdx = wipe.Body.Instructions
            .Select((instruction, i) => (instruction, i))
            .First(t => t.instruction.OpCode == OpCodes.Call &&
                        t.instruction.Operand is IMethod m && m.Name == "HardenExternalAccess").i;
        var covering = wipe.Body.ExceptionHandlers.First(eh =>
        {
            var start = wipe.Body.Instructions.IndexOf(eh.TryStart);
            var end = wipe.Body.Instructions.IndexOf(eh.HandlerEnd);
            return eh.HandlerType == ExceptionHandlerType.Catch &&
                   eh.CatchType.FullName == "System.Object" &&
                   neutralizeIdx >= start &&
                   neutralizeIdx < end;
        });
        covering.CatchType.FullName.ShouldBe("System.Object");

        var peTryEnd = wipe.Body.Instructions.IndexOf(wipe.Body.ExceptionHandlers[0].TryEnd);
        neutralizeIdx.ShouldBeGreaterThanOrEqualTo(peTryEnd);
        hardenIdx.ShouldBeGreaterThan(neutralizeIdx);

        var blt = wipe.Body.Instructions.First(i => i.OpCode == OpCodes.Blt);
        ((Instruction)blt.Operand!).OpCode.ShouldBe(OpCodes.Leave);
        var bgt = wipe.Body.Instructions.First(i => i.OpCode == OpCodes.Bgt);
        ((Instruction)bgt.Operand!).OpCode.ShouldBe(OpCodes.Leave);
    }

    [Fact]
    public async Task AntiDump_NeutralizeDumpersGatesArchitectureAndVirtualProtect()
    {
        var module = CreateTestModule();
        var obfuscator = new AntiDumpObfuscator(new Mock<ILogger<AntiDumpObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { AntiDump = true } });
        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();

        var dump = module.Types.First(t => t.Name == "<AntiDump>");
        var neutralize = dump.FindMethod("NeutralizeDumpers")!;
        neutralize.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "get_ProcessArchitecture").ShouldBeTrue();

        var vpIdx = neutralize.Body.Instructions
            .Select((instruction, i) => (instruction, i))
            .First(t => t.instruction.OpCode == OpCodes.Call &&
                        t.instruction.Operand is IMethod m && m.Name == "VirtualProtect").i;
        neutralize.Body.Instructions[vpIdx + 1].OpCode.ShouldBe(OpCodes.Brfalse);

        var wipe = dump.FindMethod("Wipe")!;
        var wipeVpIdx = wipe.Body.Instructions
            .Select((instruction, i) => (instruction, i))
            .First(t => t.instruction.OpCode == OpCodes.Call &&
                        t.instruction.Operand is IMethod m && m.Name == "VirtualProtect").i;
        wipe.Body.Instructions[wipeVpIdx + 1].OpCode.ShouldBe(OpCodes.Brfalse);
        wipe.Body.Instructions.ShouldContain(i => i.OpCode == OpCodes.Ldc_I4_M1);
    }

    [Fact]
    public async Task AntiDump_FailsWhenModuleInitializerHasNoBody()
    {
        var module = CreateTestModule();
        var global = module.GlobalType;
        foreach (var existing in global.Methods.Where(m => m.IsStaticConstructor || m.Name == ".cctor").ToList())
            global.Methods.Remove(existing);

        global.Methods.Add(new MethodDefUser(
            ".cctor",
            MethodSig.CreateStatic(module.CorLibTypes.Void),
            MethodAttributes.Private | MethodAttributes.Static |
            MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName));

        var obfuscator = new AntiDumpObfuscator(new Mock<ILogger<AntiDumpObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { AntiDump = true } });
        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain("no IL body");
    }

    [Fact]
    public async Task AntiTamper_VerifyFallsBackToProcessPath()
    {
        // Environment.ProcessPath exists from .NET 6, so the fallback is for a module that targets modern .NET;
        // FrameworkReferencesTests covers the targets that have no ProcessPath (no fallback is emitted there).
        var module = new ModuleDefUser(
            "TestAssembly",
            Guid.NewGuid(),
            new AssemblyRefUser("System.Runtime", new Version(10, 0, 0, 0), new PublicKeyToken("b03f5f7f11d50a3a"), UTF8String.Empty));
        new AssemblyDefUser("TestAssembly", new Version(1, 0, 0, 0)).Modules.Add(module);
        var obfuscator = new AntiTamperObfuscator(new Mock<ILogger<AntiTamperObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Protection = { AntiTamper = { Enabled = true, CheckEntryPoint = true } }
        });

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();

        var verify = module.Types.First(t => t.Name.String.Contains("AntiTamper")).FindMethod("Verify")!;
        var usesProcessPath = verify.Body.Instructions.Any(i =>
            i.Operand is IMethod m && m.Name == "get_ProcessPath");
        usesProcessPath.ShouldBeTrue();
        verify.IsPublic.ShouldBeFalse();
        verify.Body.Instructions.Any(i => i.Operand is IMethod m && m.Name == "FailFast")
            .ShouldBeTrue("Verify must FailFast on hash mismatch");
        verify.Body.HasExceptionHandlers.ShouldBeTrue(
            "Verify must FailFast when ReadAllBytes/hash throws, not skip later checks");
    }

    [Fact]
    public async Task StringEncryption_CallSitesUseEncodedIndex()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        var method = CreateMethodWithString(type, "GetMessage", "HelloWorldSecret");

        var obfuscator = new StringEncryptionObfuscator(new Mock<ILogger<StringEncryptionObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            StringEncryption = { Enabled = true, MinStringLength = 3 }
        });

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();

        var ldc = method.Body.Instructions.First(i => i.OpCode.Code.ToString().StartsWith("Ldc_I4", StringComparison.Ordinal));
        var value = ldc.OpCode == OpCodes.Ldc_I4_0 ? 0
            : ldc.OpCode == OpCodes.Ldc_I4_1 ? 1
            : ldc.Operand is int i ? i
            : ldc.Operand is sbyte b ? b
            : int.MinValue;
        value.ShouldNotBe(0);
    }

    [Fact]
    public async Task AntiDebug_InjectsNativeChecks()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "TestClass");
        var entry = CreateTestMethod(type, "Main", isPublic: true);
        module.EntryPoint = entry;

        var obfuscator = new AntiDebugObfuscator(new Mock<ILogger<AntiDebugObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { AntiDebug = true } });
        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();

        var anti = module.Types.First(t => t.Name == "<AntiDebug>");
        anti.FindMethod("Check").ShouldNotBeNull();
        anti.FindMethod("IsDebuggerPresent").ShouldNotBeNull();
        context.Warnings.ShouldContain(w => w.Contains("PlatformID.Win32NT", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AntiDebug_NativeAot_OmitsKernel32PInvoke()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "App");
        var entry = CreateTestMethod(type, "Main", isPublic: true);
        module.EntryPoint = entry;

        var obfuscator = new AntiDebugObfuscator(new Mock<ILogger<AntiDebugObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Protection = { AntiDebug = true },
            RuntimeProfile = RuntimeProfile.NativeAot
        });
        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();

        var anti = module.Types.First(t => t.Name == "<AntiDebug>");
        anti.FindMethod("Check").ShouldNotBeNull();
        anti.FindMethod("IsDebuggerPresent").ShouldBeNull();
        anti.Methods.ShouldNotContain(m => m.IsPinvokeImpl);

        var check = anti.FindMethod("Check")!;
        check.Body.Instructions.Any(i => i.Operand is IMethod m && m.Name == "get_IsAttached").ShouldBeTrue();
        check.Body.Instructions.Any(i => i.Operand is IMethod m && m.Name == "IsLogging").ShouldBeTrue();
        check.Body.Instructions.Any(i => i.Operand is IMethod m && m.Name == "get_TickCount").ShouldBeTrue();
        check.Body.ExceptionHandlers.ShouldBeEmpty();
        context.Warnings.ShouldContain(w => w.Contains("native P/Invoke", StringComparison.OrdinalIgnoreCase));
        module.EntryPoint.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "Check").ShouldBeTrue();
    }

    [Theory]
    [InlineData(RuntimeProfile.UnityIl2Cpp)]
    [InlineData(RuntimeProfile.BlazorWasm)]
    public async Task AntiDebug_PeBlockedProfiles_OmitKernel32PInvoke(RuntimeProfile profile)
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "App");
        module.EntryPoint = CreateTestMethod(type, "Main", isPublic: true);

        var obfuscator = new AntiDebugObfuscator(new Mock<ILogger<AntiDebugObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Protection = { AntiDebug = true },
            RuntimeProfile = profile
        });
        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();

        var anti = module.Types.First(t => t.Name == "<AntiDebug>");
        anti.FindMethod("Check").ShouldNotBeNull();
        anti.Methods.ShouldNotContain(m => m.IsPinvokeImpl);
        var check = anti.FindMethod("Check")!;
        check.Body.Instructions.Any(i => i.Operand is IMethod m && m.Name == "get_IsAttached").ShouldBeTrue();
        check.Body.Instructions.Any(i => i.Operand is IMethod m && m.Name == "IsLogging").ShouldBeTrue();
        check.Body.Instructions.Any(i => i.Operand is IMethod m && m.Name == "get_TickCount").ShouldBeTrue();
        context.Warnings.ShouldContain(w => w.Contains("native P/Invoke", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AntiDebug_ReusedInstance_ProducesIdenticalCheckBodiesAcrossRuns()
    {
        var obfuscator = new AntiDebugObfuscator(new Mock<ILogger<AntiDebugObfuscator>>().Object);

        async Task<List<string>> RunAndCollectOpNames()
        {
            var module = CreateTestModule();
            var type = CreateTestType(module, "App");
            module.EntryPoint = CreateTestMethod(type, "Main", isPublic: true);
            var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { AntiDebug = true } });
            (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
            var check = module.Types.First(t => t.Name == "<AntiDebug>").FindMethod("Check")!;
            return check.Body.Instructions
                .Select(i => i.Operand is IMethod m ? $"{i.OpCode.Name}:{m.Name}" : i.OpCode.Name)
                .ToList();
        }

        var firstRun = await RunAndCollectOpNames();
        var secondRun = await RunAndCollectOpNames();

        secondRun.ShouldBe(firstRun);
    }

    [Fact]
    public async Task Watermark_EmbedsIdOnAssembly()
    {
        var module = CreateTestModule();
        var obfuscator = new WatermarkObfuscator(new Mock<ILogger<WatermarkObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Watermark = { Enabled = true, Id = "customer-42" }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        module.Types.ShouldContain(t => t.Name == "WatermarkAttribute");
        var attr = module.Assembly.CustomAttributes.First(a => a.AttributeType.Name == "WatermarkAttribute");
        attr.ConstructorArguments[0].Value.ShouldBe("customer-42");
        var watermarkType = module.Types.First(t => t.Name == "WatermarkAttribute");
        var idField = watermarkType.FindField("Id");
        idField.ShouldNotBeNull();
        var ctor = watermarkType.FindMethod(".ctor")!;
        ctor.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldarg_1).ShouldBeTrue();
        ctor.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Stfld && i.Operand is IField f && f.Name == "Id").ShouldBeTrue();

        using var ms = new MemoryStream();
        module.Write(ms);
        ms.Position = 0;
        using var reloaded = ModuleDefMD.Load(ms);
        var reloadedAttr = reloaded.Assembly.CustomAttributes.First(a => a.AttributeType.Name == "WatermarkAttribute");
        reloadedAttr.ConstructorArguments[0].Value.ToString().ShouldBe("customer-42");
        reloaded.Types.First(t => t.Name == "WatermarkAttribute").FindField("Id").ShouldNotBeNull();
        reloaded.Types.ShouldContain(t => t.Name == "WatermarkAttribute" && t.Namespace == "Obfy.Runtime");
    }

    [Theory]
    [InlineData(false, "customer-42")]
    [InlineData(true, "")]
    [InlineData(true, " \t ")]
    public void Watermark_IsEnabled_RequiresEnabledAndNonWhitespaceId(bool enabled, string id)
    {
        var obfuscator = new WatermarkObfuscator(new Mock<ILogger<WatermarkObfuscator>>().Object);
        obfuscator.IsEnabled(new ObfySettings { Watermark = { Enabled = enabled, Id = id } }).ShouldBeFalse();
    }

    [Fact]
    public void Watermark_IsEnabled_WhenEnabledWithId()
    {
        var obfuscator = new WatermarkObfuscator(new Mock<ILogger<WatermarkObfuscator>>().Object);
        obfuscator.IsEnabled(new ObfySettings { Watermark = { Enabled = true, Id = "customer-42" } }).ShouldBeTrue();
    }

    [Fact]
    public async Task Watermark_TrimsId()
    {
        var module = CreateTestModule();
        var obfuscator = new WatermarkObfuscator(new Mock<ILogger<WatermarkObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Watermark = { Enabled = true, Id = "  customer-42  " }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        var attr = module.Assembly.CustomAttributes.First(a => a.AttributeType.Name == "WatermarkAttribute");
        attr.ConstructorArguments[0].Value.ShouldBe("customer-42");
    }

    [Fact]
    public async Task Watermark_EmptyId_ReturnsFailed()
    {
        var module = CreateTestModule();
        var obfuscator = new WatermarkObfuscator(new Mock<ILogger<WatermarkObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Watermark = { Enabled = true, Id = "  " }
        });

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain("id");
    }

    [Fact]
    public async Task Watermark_AlreadyPresentSameId_WarnsAndDoesNotDuplicate()
    {
        var module = CreateTestModule();
        var obfuscator = new WatermarkObfuscator(new Mock<ILogger<WatermarkObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Watermark = { Enabled = true, Id = "customer-42" }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        context.Warnings.Clear();

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.ProtectionsApplied.ShouldBe(0);
        module.Assembly.CustomAttributes.Count(a => a.AttributeType.Name == "WatermarkAttribute").ShouldBe(1);
        module.Types.Count(t => t.Name == "WatermarkAttribute").ShouldBe(1);
        context.Warnings.ShouldContain(w => w.Contains("already present", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Watermark_AlreadyPresentDifferentId_ReplacesId()
    {
        var module = CreateTestModule();
        var obfuscator = new WatermarkObfuscator(new Mock<ILogger<WatermarkObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Watermark = { Enabled = true, Id = "customer-42" }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        context.Settings.Watermark.Id = "customer-99";
        context.Warnings.Clear();

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.ProtectionsApplied.ShouldBe(1);
        module.Assembly.CustomAttributes.Count(a => a.AttributeType.Name == "WatermarkAttribute").ShouldBe(1);
        module.Types.Count(t => t.Name == "WatermarkAttribute").ShouldBe(1);
        module.Assembly.CustomAttributes.First(a => a.AttributeType.Name == "WatermarkAttribute")
            .ConstructorArguments[0].Value.ToString().ShouldBe("customer-99");
        context.Warnings.ShouldContain(w =>
            w.Contains("customer-42", StringComparison.Ordinal) &&
            w.Contains("customer-99", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WatermarkAndDecoys_SurviveSymbolRenaming()
    {
        var module = CreateTestModule();
        CreateTestType(module, "App");

        var watermark = new WatermarkObfuscator(new Mock<ILogger<WatermarkObfuscator>>().Object);
        var decoys = new AntiDecompilerObfuscator(new Mock<ILogger<AntiDecompilerObfuscator>>().Object);
        var dump = new AntiDumpObfuscator(new Mock<ILogger<AntiDumpObfuscator>>().Object);
        var renaming = new SymbolRenamingObfuscator(new NameGenerator(), new Mock<ILogger<SymbolRenamingObfuscator>>().Object);
        var settings = new ObfySettings
        {
            Watermark = { Enabled = true, Id = "customer-42" },
            Protection =
            {
                AntiDump = true,
                AntiDecompiler = { Enabled = true, InjectJunkTypes = false, AddSuppressIldasmAttribute = false }
            },
            SymbolRenaming = { Enabled = true, RenameTypes = true, RenameNamespaces = true, Mode = NamingMode.Sequential }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        (await watermark.ObfuscateAsync(context)).Success.ShouldBeTrue();
        (await decoys.ObfuscateAsync(context)).Success.ShouldBeTrue();
        (await dump.ObfuscateAsync(context)).Success.ShouldBeTrue();
        (await renaming.ObfuscateAsync(context)).Success.ShouldBeTrue();

        module.Types.ShouldContain(t => t.Name == WatermarkObfuscator.AttributeTypeName);
        module.Types.ShouldContain(t => t.Name == AntiDecompilerObfuscator.ConfusedByAttributeName);
        module.Types.ShouldContain(t => t.Name == AntiDecompilerObfuscator.DotfuscatorAttributeName);
        var watermarkType = module.Types.First(t => t.Name == WatermarkObfuscator.AttributeTypeName);
        watermarkType.Namespace.String.ShouldBe(WatermarkObfuscator.AttributeNamespace);
        watermarkType.FindField(WatermarkObfuscator.IdFieldName).ShouldNotBeNull();
        module.Types.Count(t => t.Namespace == WatermarkObfuscator.AttributeNamespace).ShouldBe(1);
        module.Types.ShouldNotContain(t => t.Name == "<AntiDump>" && t.Namespace == "Obfy.Runtime");

        var watermarkAttr = module.Assembly.CustomAttributes.First(a => a.AttributeType.Name == WatermarkObfuscator.AttributeTypeName);
        watermarkAttr.ConstructorArguments[0].Value.ShouldBe("customer-42");
        module.Assembly.CustomAttributes.ShouldContain(a => a.AttributeType.Name == AntiDecompilerObfuscator.ConfusedByAttributeName);
        module.Assembly.CustomAttributes.ShouldContain(a =>
            a.AttributeType.Name == AntiDecompilerObfuscator.DotfuscatorAttributeName &&
            Equals(a.ConstructorArguments[0].Value, "v5.0"));
        module.Assembly.CustomAttributes.ShouldContain(a =>
            a.AttributeType.Name == AntiDecompilerObfuscator.ConfusedByAttributeName &&
            Equals(a.ConstructorArguments[0].Value, "ConfuserEx v1.0.0"));
    }

    [Fact]
    public async Task AntiDecompiler_InjectsDecoyObfuscatorAttributes()
    {
        var module = CreateTestModule();
        var obfuscator = new AntiDecompilerObfuscator(new Mock<ILogger<AntiDecompilerObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Protection = { AntiDecompiler = { Enabled = true, InjectJunkTypes = false, AddSuppressIldasmAttribute = false } }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        module.Types.ShouldContain(t => t.Name == "ConfusedByAttribute");
        module.Types.ShouldContain(t => t.Name == "DotfuscatorAttribute");
        module.Assembly.CustomAttributes.ShouldContain(a => a.AttributeType.Name == "ConfusedByAttribute");
        module.Assembly.CustomAttributes.ShouldContain(a => a.AttributeType.Name == "DotfuscatorAttribute");
        module.Assembly.CustomAttributes.ShouldContain(a =>
            a.AttributeType.Name == "ConfusedByAttribute" && Equals(a.ConstructorArguments[0].Value, "ConfuserEx v1.0.0"));
        module.Assembly.CustomAttributes.ShouldContain(a =>
            a.AttributeType.Name == "DotfuscatorAttribute" && Equals(a.ConstructorArguments[0].Value, "v5.0"));
    }

    [Fact]
    public async Task AntiDecompiler_DecoysAlreadyPresent_WarnsAndDoesNotDuplicate()
    {
        var module = CreateTestModule();
        var obfuscator = new AntiDecompilerObfuscator(new Mock<ILogger<AntiDecompilerObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Protection = { AntiDecompiler = { Enabled = true, InjectJunkTypes = false, AddSuppressIldasmAttribute = false } }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        context.Warnings.Clear();

        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        module.Types.Count(t => t.Name == AntiDecompilerObfuscator.ConfusedByAttributeName).ShouldBe(1);
        module.Types.Count(t => t.Name == AntiDecompilerObfuscator.DotfuscatorAttributeName).ShouldBe(1);
        context.Warnings.ShouldContain(w => w.Contains("decoy", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AntiDecompiler_HonorsCancellationDuringJunkInjection()
    {
        var module = CreateTestModule();
        var obfuscator = new AntiDecompilerObfuscator(new Mock<ILogger<AntiDecompilerObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Protection = { AntiDecompiler = { Enabled = true, InjectJunkTypes = true, JunkTypeCount = 10 } }
        });
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => obfuscator.ObfuscateAsync(context, cts.Token));
    }

    [Fact]
    public async Task AntiDecompiler_AddDecoyAttributesFalse_LeavesNamesAlone()
    {
        var module = CreateTestModule();
        var obfuscator = new AntiDecompilerObfuscator(new Mock<ILogger<AntiDecompilerObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            Protection =
            {
                AntiDecompiler =
                {
                    Enabled = true,
                    InjectJunkTypes = true,
                    JunkTypeCount = 1,
                    AddSuppressIldasmAttribute = false,
                    AddDecoyAttributes = false
                }
            }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();
        module.Types.ShouldNotContain(t => t.Name == AntiDecompilerObfuscator.ConfusedByAttributeName);
        module.Types.ShouldNotContain(t => t.Name == AntiDecompilerObfuscator.DotfuscatorAttributeName);
        module.Types.Count(IsInjectedJunkType).ShouldBe(1);
    }

    [Fact]
    public async Task MethodEncryption_InjectsDecryptor()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Work");
        var method = CreateMethodWithMultipleInstructions(type, "Go", 12);

        var obfuscator = new MethodEncryptionObfuscator(new Mock<ILogger<MethodEncryptionObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { MethodEncryption = true } });
        var result = await obfuscator.ObfuscateAsync(context);
        result.Success.ShouldBeTrue();
        result.Statistics.ProtectionsApplied.ShouldBeGreaterThan(0);
        module.Types.ShouldContain(t => t.Name == "<MethodCrypt>");
        context.MethodEncryptionMetadata.ShouldNotBeNull();
        context.MethodEncryptionMetadata!.Entries.Count.ShouldBeGreaterThan(0);

        var decrypt = module.Types.First(t => t.Name == "<MethodCrypt>").FindMethod("DecryptBodies")!;
        var catchNames = decrypt.Body.ExceptionHandlers
            .Select(h => h.CatchType?.Name.String)
            .ToList();
        catchNames.ShouldContain("DllNotFoundException");
        catchNames.ShouldContain("EntryPointNotFoundException");
        catchNames.ShouldNotContain("Object");
        decrypt.Body.Instructions.Any(i => i.Operand is IMethod m && m.Name == "FailFast")
            .ShouldBeTrue("DecryptBodies must FailFast when VirtualProtect returns false");
        decrypt.Body.Instructions.Count(i => i.OpCode.Code == Code.Ldc_I4_M1).ShouldBeGreaterThan(0);
        decrypt.Body.Instructions.Count(i => i.OpCode.Code == Code.Beq).ShouldBeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public void MethodEncryption_IsDisabledForNativeAotProfile()
    {
        var obfuscator = new MethodEncryptionObfuscator(new Mock<ILogger<MethodEncryptionObfuscator>>().Object);
        obfuscator.IsEnabled(new ObfySettings
        {
            Protection = { MethodEncryption = true },
            RuntimeProfile = RuntimeProfile.NativeAot
        }).ShouldBeFalse();
        obfuscator.IsEnabled(new ObfySettings
        {
            Protection = { MethodEncryption = true },
            RuntimeProfile = RuntimeProfile.Default
        }).ShouldBeTrue();
    }

    [Fact]
    public void AntiDump_IsDisabledForUnityIl2CppProfile()
    {
        var obfuscator = new AntiDumpObfuscator(new Mock<ILogger<AntiDumpObfuscator>>().Object);
        obfuscator.IsEnabled(new ObfySettings
        {
            Protection = { AntiDump = true },
            RuntimeProfile = RuntimeProfile.UnityIl2Cpp
        }).ShouldBeFalse();
        obfuscator.IsEnabled(new ObfySettings
        {
            Protection = { AntiDump = true },
            RuntimeProfile = RuntimeProfile.BlazorWasm
        }).ShouldBeFalse();
        obfuscator.IsEnabled(new ObfySettings
        {
            Protection = { AntiDump = true },
            RuntimeProfile = RuntimeProfile.NativeAot
        }).ShouldBeFalse();
        obfuscator.IsEnabled(new ObfySettings
        {
            Protection = { AntiDump = true },
            RuntimeProfile = RuntimeProfile.Default
        }).ShouldBeTrue();
    }

    [Fact]
    public void DependencyEmbedding_IsEnabled_RespectsSettingsAndProfiles()
    {
        var obfuscator = new DependencyEmbeddingObfuscator(new Mock<ILogger<DependencyEmbeddingObfuscator>>().Object);
        obfuscator.IsEnabled(new ObfySettings { DependencyEmbedding = { Enabled = true } }).ShouldBeTrue();
        obfuscator.IsEnabled(new ObfySettings { DependencyEmbedding = { Enabled = false } }).ShouldBeFalse();
        obfuscator.IsEnabled(new ObfySettings
        {
            DependencyEmbedding = { Enabled = true },
            RuntimeProfile = RuntimeProfile.NativeAot
        }).ShouldBeFalse();
        obfuscator.IsEnabled(new ObfySettings
        {
            DependencyEmbedding = { Enabled = true },
            RuntimeProfile = RuntimeProfile.UnityIl2Cpp
        }).ShouldBeFalse();
        obfuscator.IsEnabled(new ObfySettings
        {
            DependencyEmbedding = { Enabled = true },
            RuntimeProfile = RuntimeProfile.BlazorWasm
        }).ShouldBeFalse();
    }

    [Fact]
    public async Task DependencyEmbedding_WarnsWhenInputPathMissing()
    {
        var module = CreateTestModule();
        var obfuscator = new DependencyEmbeddingObfuscator(new Mock<ILogger<DependencyEmbeddingObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings { DependencyEmbedding = { Enabled = true } });

        var result = await obfuscator.ObfuscateAsync(context);

        result.Success.ShouldBeTrue();
        result.Statistics.AssembliesEmbedded.ShouldBe(0);
        context.Warnings.ShouldContain(w => w.Contains("input path is missing", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DependencyEmbedding_WarnsWhenNoUserAssembliesArePacked()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"obfy-emb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var input = Path.Combine(dir, "App.dll");
            File.WriteAllBytes(input, new byte[] { 0 });
            var module = CreateTestModule();
            var obfuscator = new DependencyEmbeddingObfuscator(new Mock<ILogger<DependencyEmbeddingObfuscator>>().Object);
            var context = PipelineContext.ForAssembly(module, new ObfySettings { DependencyEmbedding = { Enabled = true } });
            context.InputPath = input;

            var result = await obfuscator.ObfuscateAsync(context);

            result.Success.ShouldBeTrue();
            result.Statistics.AssembliesEmbedded.ShouldBe(0);
            context.Warnings.ShouldContain(w => w.Contains("no referenced assemblies were packed", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task MethodEncryption_AssignsDistinctPerMethodKeys()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Work");
        CreateMethodWithMultipleInstructions(type, "A", 12);
        CreateMethodWithMultipleInstructions(type, "B", 12);

        var obfuscator = new MethodEncryptionObfuscator(new Mock<ILogger<MethodEncryptionObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { MethodEncryption = true } });
        var result = await obfuscator.ObfuscateAsync(context);

        result.Success.ShouldBeTrue();
        var meta = context.MethodEncryptionMetadata;
        meta.ShouldNotBeNull();
        meta!.Entries.Count.ShouldBe(2);
        meta.MasterKey.ShouldNotBeNull();
        meta.MasterKey!.Length.ShouldBe(MethodEncryptionMetadata.MasterKeySize);
        (((ulong)meta.Entries[0].NonceHi << 32) | meta.Entries[0].NonceLo)
            .ShouldNotBe(((ulong)meta.Entries[1].NonceHi << 32) | meta.Entries[1].NonceLo);
        meta.Entries.ShouldAllBe(e => e.NonceLo != 0 || e.NonceHi != 0);
        meta.Entries[0].Key.ShouldNotBe(meta.Entries[1].Key);
        meta.Entries.ShouldAllBe(e => e.Key != 0);
        result.Statistics.MethodsEncrypted.ShouldBe(2);
    }

    [Fact]
    public async Task MethodEncryption_WarnsWhenManyGenericMethodsSkipped()
    {
        var module = CreateTestModule();
        var generic = new TypeDefUser("TestNamespace", "Box`1", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.NotPublic | TypeAttributes.Class
        };
        generic.GenericParameters.Add(new GenericParamUser(0, GenericParamAttributes.NonVariant, "T"));
        module.Types.Add(generic);
        CreateMethodWithMultipleInstructions(generic, "G0", 12);
        CreateMethodWithMultipleInstructions(generic, "G1", 12);
        CreateMethodWithMultipleInstructions(generic, "G2", 12);
        CreateMethodWithMultipleInstructions(generic, "G3", 12);

        var concrete = CreateTestType(module, "Work");
        CreateMethodWithMultipleInstructions(concrete, "Go", 12);

        var obfuscator = new MethodEncryptionObfuscator(new Mock<ILogger<MethodEncryptionObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { MethodEncryption = true } });
        var result = await obfuscator.ObfuscateAsync(context);

        result.Success.ShouldBeTrue();
        result.Statistics.ProtectionsApplied.ShouldBe(1);
        context.Warnings.ShouldContain(w => w.Contains("generic", StringComparison.OrdinalIgnoreCase));
        context.Warnings.ShouldContain(w => w.Contains("Windows", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task MethodEncryption_DoesNotWarnWhenGenericShareIsBelow25Percent()
    {
        var module = CreateTestModule();
        var generic = new TypeDefUser("TestNamespace", "Box`1", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.NotPublic | TypeAttributes.Class
        };
        generic.GenericParameters.Add(new GenericParamUser(0, GenericParamAttributes.NonVariant, "T"));
        module.Types.Add(generic);
        CreateMethodWithMultipleInstructions(generic, "G0", 12);

        var concrete = CreateTestType(module, "Work");
        CreateMethodWithMultipleInstructions(concrete, "A", 12);
        CreateMethodWithMultipleInstructions(concrete, "B", 12);
        CreateMethodWithMultipleInstructions(concrete, "C", 12);
        CreateMethodWithMultipleInstructions(concrete, "D", 12);

        var obfuscator = new MethodEncryptionObfuscator(new Mock<ILogger<MethodEncryptionObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { MethodEncryption = true } });
        var result = await obfuscator.ObfuscateAsync(context);

        result.Success.ShouldBeTrue();
        context.SkippedItems.Count(s => s.Reason == SkipReason.GenericMethod).ShouldBe(1);
        context.Warnings.ShouldNotContain(w => w.Contains("generic", StringComparison.OrdinalIgnoreCase));
        context.Warnings.ShouldContain(w => w.Contains("Windows", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task MethodEncryption_SkipsGenericMethodsOnConcreteTypes()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Work");
        var genericMethod = CreateMethodWithMultipleInstructions(type, "Foo", 12);
        genericMethod.GenericParameters.Add(new GenericParamUser(0, GenericParamAttributes.NonVariant, "T"));
        CreateMethodWithMultipleInstructions(type, "Go", 12);

        var obfuscator = new MethodEncryptionObfuscator(new Mock<ILogger<MethodEncryptionObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { MethodEncryption = true } });
        var result = await obfuscator.ObfuscateAsync(context);

        result.Success.ShouldBeTrue();
        context.SkippedItems.ShouldContain(s =>
            s.Reason == SkipReason.GenericMethod && s.ItemName.Contains("Foo"));
        context.MethodEncryptionMetadata!.Entries.ShouldNotContain(e => e.Method.Name == "Foo");
        context.MethodEncryptionMetadata.Entries.ShouldContain(e => e.Method.Name == "Go");
    }

    [Fact]
    public async Task MethodEncryption_WarnsWhenNoEligibleMethods()
    {
        var module = CreateTestModule();
        CreateTestType(module, "Empty");

        var obfuscator = new MethodEncryptionObfuscator(new Mock<ILogger<MethodEncryptionObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings { Protection = { MethodEncryption = true } });
        var result = await obfuscator.ObfuscateAsync(context);

        result.Success.ShouldBeTrue();
        result.Statistics.MethodsEncrypted.ShouldBe(0);
        context.Warnings.ShouldContain(w =>
            w.Contains("no eligible", StringComparison.OrdinalIgnoreCase)
            || w.Contains("no methods", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MethodEncryptionMetadata_RejectsZeroKeysAndEmptyEntries()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Work");
        var method = CreateMethodWithMultipleInstructions(type, "Go", 12);

        Should.Throw<ArgumentOutOfRangeException>(() => new EncryptedMethodBody(method, 0));
        Should.Throw<ArgumentOutOfRangeException>(() => new EncryptedMethodBody(method, 0u, 0u));
        Should.Throw<ArgumentException>(() =>
            new MethodEncryptionMetadata(Array.Empty<EncryptedMethodBody>()));
    }

    [Fact]
    public void MethodBodyPeEncryptor_ThrowsWhenMethodCannotBeMapped()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Work");
        var method = CreateMethodWithMultipleInstructions(type, "Ghost", 12);
        var dir = Path.Combine(Path.GetTempPath(), $"obfy-pe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var pePath = Path.Combine(dir, "empty.dll");
            var empty = CreateTestModule();
            empty.Write(pePath);

            var metadata = new MethodEncryptionMetadata([new EncryptedMethodBody(method, 7)]);
            Should.Throw<InvalidOperationException>(() => MethodBodyPeEncryptor.Encrypt(pePath, metadata));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task ControlFlow_ObfuscatesRuntimeHelperMethods()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Greeter", isPublic: true);
        CreateMethodWithString(type, "GetMessage", "HelloWorldSecret");

        var settings = new ObfySettings
        {
            StringEncryption = { Enabled = true, MinStringLength = 3 },
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Switch, Intensity = 10 }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        (await new StringEncryptionObfuscator(new Mock<ILogger<StringEncryptionObfuscator>>().Object)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();

        var result = await new ControlFlowObfuscator(new Mock<ILogger<ControlFlowObfuscator>>().Object)
            .ObfuscateAsync(context);
        result.Success.ShouldBeTrue();

        var helpers = RuntimeHelperMethods(module, skipCctor: true, skipPinvoke: true)
            .Where(m => m.HasBody && m.Body.Instructions.Count >= 5)
            .ToList();
        helpers.ShouldNotBeEmpty();
        helpers.Count(LooksControlFlowObfuscated)
            .ShouldBe(helpers.Count, "runtime helpers must be obfuscated even at low intensity");
    }

    [Fact]
    public async Task ControlFlow_DoesNotObfuscateHelperCctorOrPInvoke()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "App");
        var entry = CreateTestMethod(type, "Main", isPublic: true);
        module.EntryPoint = entry;
        CreateMethodWithString(type, "GetMessage", "HelloWorldSecret");

        var settings = new ObfySettings
        {
            StringEncryption = { Enabled = true, MinStringLength = 3 },
            Protection = { AntiDebug = true },
            ControlFlow = { Enabled = true, Mode = ControlFlowMode.Switch, Intensity = 100 }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        (await new StringEncryptionObfuscator(new Mock<ILogger<StringEncryptionObfuscator>>().Object)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();
        (await new AntiDebugObfuscator(new Mock<ILogger<AntiDebugObfuscator>>().Object)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();
        (await new ControlFlowObfuscator(new Mock<ILogger<ControlFlowObfuscator>>().Object)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();

        var cctors = RuntimeHelperMethods(module, skipCctor: false, skipPinvoke: true)
            .Where(m => m.IsStaticConstructor)
            .ToList();
        cctors.ShouldNotBeEmpty();
        cctors.Count(LooksControlFlowObfuscated).ShouldBe(0);

        var pinvoke = RuntimeHelperMethods(module, skipCctor: true, skipPinvoke: false)
            .Where(m => m.IsPinvokeImpl)
            .ToList();
        pinvoke.ShouldNotBeEmpty();
        pinvoke.ShouldAllBe(m => !m.HasBody || m.Body.Instructions.Count == 0);
    }

    [Fact]
    public async Task ReferenceProxy_ProxiesCallsToRuntimeHelpers()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Greeter", isPublic: true);
        var method = CreateMethodWithString(type, "GetMessage", "HelloWorldSecret");

        var settings = new ObfySettings
        {
            StringEncryption = { Enabled = true, MinStringLength = 3 },
            Protection = { ReferenceProxy = true }
        };
        var context = PipelineContext.ForAssembly(module, settings);

        (await new StringEncryptionObfuscator(new Mock<ILogger<StringEncryptionObfuscator>>().Object)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();
        (await new ReferenceProxyObfuscator(new Mock<ILogger<ReferenceProxyObfuscator>>().Object)
            .ObfuscateAsync(context)).Success.ShouldBeTrue();

        var call = method.Body.Instructions.First(i => i.OpCode == OpCodes.Call);
        var called = (IMethod)call.Operand;
        called.DeclaringType.Name.String.ShouldBe("<RefProxy>");
    }

    [Fact]
    public async Task StringEncryption_EmitsMultipleDecryptEntryPoints()
    {
        var module = CreateTestModule();
        var type = CreateTestType(module, "Greeter", isPublic: true);
        var m0 = CreateMethodWithString(type, "A", "FirstSecretString");
        var m1 = CreateMethodWithString(type, "B", "SecondSecretString");
        var m2 = CreateMethodWithString(type, "C", "ThirdSecretString");

        var obfuscator = new StringEncryptionObfuscator(new Mock<ILogger<StringEncryptionObfuscator>>().Object);
        var context = PipelineContext.ForAssembly(module, new ObfySettings
        {
            StringEncryption = { Enabled = true, MinStringLength = 3 }
        });

        (await obfuscator.ObfuscateAsync(context)).Success.ShouldBeTrue();

        var decryptor = module.Types.First(t => t.Namespace == "Obfy.Runtime");
        var entryPoints = decryptor.Methods
            .Where(IsStringDecryptEntryPoint)
            .ToList();
        entryPoints.Count.ShouldBeGreaterThanOrEqualTo(3);

        var targets = new[] { m0, m1, m2 }
            .Select(m => (IMethod)m.Body.Instructions.First(i => i.OpCode == OpCodes.Call).Operand)
            .Select(c => c.FullName)
            .Distinct()
            .ToList();
        targets.Count.ShouldBe(3);
    }

    private static IEnumerable<MethodDef> RuntimeHelperMethods(ModuleDef module, bool skipCctor, bool skipPinvoke)
    {
        foreach (var type in module.GetTypes())
        {
            if (type.Namespace != "Obfy.Runtime" && !type.Namespace.StartsWith("Obfy.Runtime."))
                continue;
            foreach (var method in type.Methods)
            {
                if (skipCctor && method.IsStaticConstructor)
                    continue;
                if (skipPinvoke && method.IsPinvokeImpl)
                    continue;
                yield return method;
            }
        }
    }

    private static bool LooksControlFlowObfuscated(MethodDef method)
    {
        if (!method.HasBody)
            return false;
        return method.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Switch
            || i.OpCode == OpCodes.Beq
            || (i.Operand is IMethod m && m.Name.String is
                "get_TickCount" or "get_TickCount64" or "get_ProcessorCount"
                or "get_CurrentManagedThreadId" or "get_MaxGeneration"));
    }

    private static bool IsStringDecryptEntryPoint(MethodDef method)
    {
        if (method.IsConstructor || method.MethodSig == null)
            return false;
        if (method.MethodSig.Params.Count != 2)
            return false;
        return method.MethodSig.RetType.ElementType == ElementType.String
            && method.MethodSig.Params[0].ElementType == ElementType.I4
            && method.MethodSig.Params[1].ElementType == ElementType.I4;
    }

    private static int? TryReadLdcI4(Instruction instruction)
    {
        if (instruction.OpCode == OpCodes.Ldc_I4_M1) return -1;
        if (instruction.OpCode == OpCodes.Ldc_I4_0) return 0;
        if (instruction.OpCode == OpCodes.Ldc_I4_1) return 1;
        if (instruction.OpCode == OpCodes.Ldc_I4_2) return 2;
        if (instruction.OpCode == OpCodes.Ldc_I4_3) return 3;
        if (instruction.OpCode == OpCodes.Ldc_I4_4) return 4;
        if (instruction.OpCode == OpCodes.Ldc_I4_5) return 5;
        if (instruction.OpCode == OpCodes.Ldc_I4_6) return 6;
        if (instruction.OpCode == OpCodes.Ldc_I4_7) return 7;
        if (instruction.OpCode == OpCodes.Ldc_I4_8) return 8;
        if (instruction.OpCode == OpCodes.Ldc_I4_S && instruction.Operand is sbyte sb) return sb;
        if (instruction.OpCode == OpCodes.Ldc_I4 && instruction.Operand is int i) return i;
        return null;
    }

    #endregion
}
