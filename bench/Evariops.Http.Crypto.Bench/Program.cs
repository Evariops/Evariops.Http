using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Evariops.Http.Tls;

// What each call to the cryptography of a server costs, by .NET and by AWS-LC. That they agree is for the tests to say:
//   dotnet run --project bench/Evariops.Http.Crypto.Bench -c Release -- [threads] [what the names of the rows hold]
int threads = args.Length > 0 && int.TryParse(args[0], out int asked) ? asked : Math.Max(Environment.ProcessorCount / 2, 1);
string only = args.Length > 1 ? args[1] : args.FirstOrDefault(static a => !int.TryParse(a, out _)) ?? "";
if (!AwsLcCryptography.IsSupported)
{
    Console.Error.WriteLine("AWS-LC is not there. To make it, as src/Evariops.Http.AwsLc/README.md says:\n  dotnet msbuild src/Evariops.Http.AwsLc -t:BuildAwsLc");
    return 1;
}

TlsCryptography[] libraries = [TlsCryptography.DotNet, AwsLcCryptography.Instance];
(string Name, Func<TlsCryptography, Action> Of)[] rows =
[
    ("AES-256-GCM, seal 64 bytes", static c => Seal(c, 64)),
    ("AES-256-GCM, seal 1200 bytes", static c => Seal(c, 1200)),
    ("AES-256-GCM, seal 16 KiB", static c => Seal(c, 16384)),
    ("AES-256-GCM, open 1200 bytes", static c => Open(c, 1200)),
    ("AES-256-GCM, a new key", static c => { byte[] key = new byte[32]; return () => c.NewCipher(key).Dispose(); }),
    ("AES-256, one block", static c => { TlsBlock block = c.NewBlock(new byte[32]); byte[] from = new byte[16], into = new byte[16]; return () => block.Encrypt(from, into); }),
    ("HKDF-Expand-Label", static c => { byte[] secret = new byte[48], context = new byte[48], into = new byte[48]; return () => KeySchedule.ExpandLabel(c, HashAlgorithmName.SHA384, secret, "s hs traffic"u8, context, into); }),
    ("HMAC-SHA384, 48 bytes", static c => { byte[] key = new byte[48], text = new byte[48], into = new byte[48]; return () => c.Hmac(HashAlgorithmName.SHA384, key, text, into); }),
    ("X25519, a key and a secret", static c => { using var key = X25519DiffieHellman.GenerateKey(); byte[] theirs = key.ExportPublicKey(), ours = new byte[32], secret = new byte[32]; return () => c.TryAgreeX25519(theirs, ours, secret); }),
    ("ML-KEM-768, encapsulate", static c => Encapsulate(c, MLKemAlgorithm.MLKem768)),
    ("ML-KEM-1024, encapsulate", static c => Encapsulate(c, MLKemAlgorithm.MLKem1024)),
    ("ECDSA P-384, sign", static c => Sign(c, TlsProfile.Web, Certificates.Web)),
    ("ML-DSA-87, sign", static c => Sign(c, TlsProfile.Strict, Certificates.Strict)),
    ("RSA 2048, sign", static c => Sign(c, TlsProfile.Compatible, Certificates.Rsa(2048))),
    ("RSA 3072, sign", static c => Sign(c, TlsProfile.Compatible, Certificates.Rsa(3072))),
    ("RSA 4096, sign", static c => Sign(c, TlsProfile.Compatible, Certificates.Rsa(4096))),
];

Console.WriteLine($".NET {Environment.Version}; {AwsLcCryptography.Version}; {Environment.ProcessorCount} CPUs.");
foreach (int count in (int[])[1, .. threads > 1 ? [threads] : Array.Empty<int>()])
{
    Console.WriteLine($"\nIn a second, by {count} thread{(count > 1 ? "s" : "")}:\n");
    Console.WriteLine($"| {"",-30} | {".NET",15} | {"AWS-LC",15} |         |\n|:{new string('-', 30)}-|----------------:|----------------:|--------:|");
    foreach ((string name, Func<TlsCryptography, Action> of) in rows.Where(r => r.Name.Contains(only, StringComparison.OrdinalIgnoreCase)))
    {
        double[] rates = Measure(libraries, of, count);
        Console.WriteLine($"| {name,-30} | {rates[0],15:N0} | {rates[1],15:N0} | {rates[1] / rates[0],6:0.00}x |");
    }
}

return 0;

// The libraries take turns, so that a machine that warms up or has something else to do is slow for all: each has the median of its turns
static double[] Measure(TlsCryptography[] libraries, Func<TlsCryptography, Action> of, int threads)
{
    const int Turns = 5;
    Action[][] all = [.. libraries.Select(l => (Action[])[.. Enumerable.Range(0, threads).Select(_ => of(l))])];
    double[][] rates = [.. libraries.Select(static _ => new double[Turns])];
    foreach (Action[] acts in all)
        Turn(acts, TimeSpan.FromMilliseconds(250)); // .NET compiles what is called often, and once more what is called more often
    for (int turn = 0; turn < Turns; turn++)
    {
        for (int i = 0; i < all.Length; i++)
            rates[i][turn] = Turn(all[i], TimeSpan.FromMilliseconds(100));
    }

    return [.. rates.Select(static r => r.Order().ElementAt(Turns / 2))];
}

static double Turn(Action[] acts, TimeSpan time)
{
    long done = 0;
    bool isOver = false;
    using var start = new Barrier(acts.Length + 1);
    Thread[] threads = [.. acts.Select(act => new Thread(() =>
    {
        long mine = 0;
        start.SignalAndWait();
        while (!Volatile.Read(ref isOver))
        {
            act();
            mine++;
        }

        Interlocked.Add(ref done, mine);
    }))];
    foreach (Thread thread in threads)
        thread.Start();
    start.SignalAndWait();
    long since = Stopwatch.GetTimestamp();
    Thread.Sleep(time);
    Volatile.Write(ref isOver, true);
    TimeSpan took = Stopwatch.GetElapsedTime(since);
    foreach (Thread thread in threads)
        thread.Join();
    return done / took.TotalSeconds;
}

static Action Seal(TlsCryptography cryptography, int length)
{
    TlsCipher cipher = cryptography.NewCipher(new byte[32]);
    byte[] nonce = new byte[TlsCipher.Nonce], text = new byte[length], tag = new byte[TlsCipher.Tag], shown = new byte[5];
    return () => cipher.Seal(nonce, text, text, tag, shown);
}

static Action Open(TlsCryptography cryptography, int length)
{
    TlsCipher cipher = cryptography.NewCipher(new byte[32]);
    byte[] nonce = new byte[TlsCipher.Nonce], sealedText = new byte[length], text = new byte[length], tag = new byte[TlsCipher.Tag], shown = new byte[5];
    cipher.Seal(nonce, sealedText, sealedText, tag, shown);
    return () =>
    {
        if (!cipher.TryOpen(nonce, sealedText, tag, text, shown))
            throw new CryptographicException("It does not open what it sealed.");
    };
}

static Action Encapsulate(TlsCryptography cryptography, MLKemAlgorithm algorithm)
{
    using MLKem key = MLKem.GenerateKey(algorithm);
    byte[] theirs = key.ExportEncapsulationKey(), ciphertext = new byte[algorithm.CiphertextSizeInBytes], secret = new byte[32];
    return () => cryptography.TryEncapsulate(algorithm, theirs, ciphertext, secret);
}

static Action Sign(TlsCryptography cryptography, TlsProfile profile, X509Certificate2 certificate)
{
    // Of one certificate for all threads, as a server has it
    TlsSigner signer = cryptography.NewSigner(certificate, profile);
    byte[] content = new byte[64 + 34 + 48], signature = new byte[TlsProfile.MostSignature];
    return () => signer.Sign(content, signature);
}

internal static class Certificates
{
#pragma warning disable SYSLIB5006 // to make certificates of ML-DSA is still experimental, to use them is not
    public static X509Certificate2 Strict { get; } = Sign(new CertificateRequest(new X500DistinguishedName("CN=localhost"), MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa87)));
#pragma warning restore SYSLIB5006

    public static X509Certificate2 Web { get; } = Sign(new CertificateRequest("CN=localhost", ECDsa.Create(ECCurve.NamedCurves.nistP384), HashAlgorithmName.SHA384));

    public static X509Certificate2 Rsa(int bits) => Sign(new CertificateRequest("CN=localhost", RSA.Create(bits), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

    private static X509Certificate2 Sign(CertificateRequest request) => request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
}
