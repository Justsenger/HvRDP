using System.Net.Security;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HvRDP.Tests.TransportSecurity;

// These methods have no injectable OS boundary. Compile their current source in
// memory with test-only peers. No native imports, service access or credential handles.
internal static class OfflineSource
{
    private static readonly Lazy<Assembly> Fixture = new(Compile);

    private static Type FixtureType(string name) =>
        Fixture.Value.GetType($"{typeof(OfflineSource).Namespace}.{name}", throwOnError: true)!;

    internal static void VerifyImage(string path, uint pid) =>
        FixtureType("ImageCheck").GetMethod("Check")!.CreateDelegate<Action<string, uint>>()(path, pid);

    internal static IUpgrade NewUpgrade(ObservedSsl outer) =>
        (IUpgrade)Activator.CreateInstance(FixtureType("TlsUpgrade"), outer)!;

    internal static Task Authenticate(Stream stream) =>
        FixtureType("ScriptedAuth").GetMethod("Run")!.CreateDelegate<Func<Stream, Task>>()(stream);

    private static Assembly Compile()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "HvRDP.slnx"))) root = root.Parent;
        Assert.IsNotNull(root);
        string source = Path.Combine(root.FullName, "src", "Transport", "Connection");
        var options = new CSharpParseOptions(LanguageVersion.Preview);
        TypeDeclarationSyntax Load(string file) =>
            CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(source, file + ".cs")), options)
                .GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>().First();
        static string Method(TypeDeclarationSyntax type, string name) =>
            type.Members.OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == name).ToString();

        var tls = Load("Loopback/VmConnectTransport");
        var verifier = Load("Loopback/VmmsPeerVerifier");
        var pathBody = verifier.Members.OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.Text == "VerifyProcessIsSystemVmms").Body!;
        // Start directly after the native query, at the expected-path declaration.
        var pathCheck = pathBody.Statements.OfType<TryStatementSyntax>().Single().Block.Statements
            .SkipWhile(s => s is not LocalDeclarationStatementSyntax local ||
                !local.Declaration.Variables.Any(v => v.Identifier.Text == "expectedPath")).ToArray();
        Assert.IsTrue(pathCheck.Length >= 2);
        var cred = Load("Security/CredSspClient");
        var constants = cred.Members.Where(m => m switch
        {
            FieldDeclarationSyntax f => f.Declaration.Variables.Single().Identifier.Text is
                "ClientProtocolVersion" or "CredSspMaxPduBytes" or "SecEOk" or "SecIContinueNeeded",
            PropertyDeclarationSyntax p => p.Identifier.Text.EndsWith("BindingPrefix", StringComparison.Ordinal),
            _ => false
        });

        var code = $$"""
            #nullable enable
            using System;
            using System.Buffers;
            using System.Collections.Generic;
            using System.IO;
            using System.Net.Security;
            using System.Security.Authentication;
            using System.Security.Cryptography;
            using System.Security.Cryptography.X509Certificates;
            using System.Threading;
            using System.Threading.Tasks;
            using SslStream = HvRDP.Tests.TransportSecurity.ObservedSsl;

            namespace HvRDP.Tests.TransportSecurity;

            public static class ImageCheck
            {
                public static void Check(string actualPath, uint pid)
                {
                    {{string.Join("\n", pathCheck.Select(s => s.ToString()))}}
                }
            }

            public sealed class TlsUpgrade(SslStream outer) : IUpgrade
            {
                private int _disposed;
                private readonly SslStream _sslStream = outer;
                private SslStream? _innerSslStream;
                private const int _localPort = 50001;
                private const uint _verifiedVmmsPid = 421;
                public SslStream? Inner => _innerSslStream;
                private static class VmmsPeerVerifier
                {
                    public static void VerifyEstablishedLoopbackPeer(int port, uint pid)
                    {
                        if (port != 50001 || pid != 421) throw new InvalidOperationException();
                    }
                }

                {{Method(tls, "ReleaseChainElements")}}
                {{Method(tls, "UpgradeInnerTlsAsync")}}
            }

            {{Load("Encoding/Asn1DerReader")}}
            {{Load("Encoding/Asn1DerWriter")}}

            internal sealed class VmConnectTransport(Stream wire)
            {
                public byte[] ServerPublicKey { get; } = [0x30, 0x02, 0x01];
                public ValueTask<int> ReadAsync(Memory<byte> data, CancellationToken token) => wire.ReadAsync(data, token);
                public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token) => wire.WriteAsync(data, token);
            }

            internal sealed class ScriptedAuth
            {
                public static Task Run(Stream wire) =>
                    new ScriptedAuth().AuthenticateAsync(new VmConnectTransport(wire), null, default);

                // Only scripted byte arrays reach these stand-ins for the native package.
                private void AcquireCredentials() { }
                private void QuerySizes() { }
                private byte[] EncryptBlob(byte[] input) => input;
                private byte[] DecryptBlob(byte[] input) => input;
                private int StepInitializeSecurityContext(string name, byte[]? token, out byte[]? output)
                {
                    output = token is null ? [0x11] : null;
                    return token is null ? SecIContinueNeeded : SecEOk;
                }

                {{string.Join("\n", constants.Select(m => m.ToString()))}}
                {{string.Join("\n", Load("Security/CredSspClient.Messages").Members.Select(m => m.ToString()))}}
                {{Method(cred, "AuthenticateAsync")}}
            }
            """;
        string assemblies = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        var references = assemblies.Split(Path.PathSeparator)
            .Where(path => Path.GetFileName(path).StartsWith("System.", StringComparison.Ordinal))
            .Append(typeof(HvRdpLimits).Assembly.Location)
            .Append(typeof(OfflineSource).Assembly.Location)
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("Track01Offline", [CSharpSyntaxTree.ParseText(code, options)],
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        var result = compilation.Emit(image);
        Assert.IsTrue(result.Success, string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return Assembly.Load(image.ToArray());
    }
}

public interface IUpgrade
{
    ObservedSsl? Inner { get; }
    Task UpgradeInnerTlsAsync(CancellationToken cancellationToken);
}

// The outer stream retains a reference even if the upgrade throws before publication.
public sealed class ObservedSsl : SslStream
{
    public ObservedSsl(Stream inner, bool leaveInnerStreamOpen) : base(inner, leaveInnerStreamOpen)
    {
        if (inner is ObservedSsl outer) outer.Attempt = this;
    }

    public ObservedSsl? Attempt { get; private set; }
    public SslClientAuthenticationOptions? Options { get; private set; }
    public bool Released { get; private set; }

    public new Task AuthenticateAsClientAsync(SslClientAuthenticationOptions options, CancellationToken cancellationToken)
    {
        Options = options;
        return base.AuthenticateAsClientAsync(options, cancellationToken).WaitAsync(TimeSpan.FromSeconds(5));
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Released = true;
    }
}
