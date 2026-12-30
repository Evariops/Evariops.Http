using System.Diagnostics;
using System.Security.Cryptography;
using Evariops.Http.AwsLc;
using Evariops.Http.Crypto.Bench;

// What the cryptography of a connection costs, by the library that the server has and by AWS-LC:
//   dotnet run --project bench/Evariops.Http.Crypto.Bench -c Release -- [threads] [what the names of the rows hold]
int threads = args.Length > 0 && int.TryParse(args[0], out int asked) ? asked : Math.Max(Environment.ProcessorCount / 2, 1);
string only = args.Length > 1 ? args[1] : args.FirstOrDefault(static a => !int.TryParse(a, out _)) ?? "";
if (!AwsLc.IsThere)
{
    Console.Error.WriteLine("AWS-LC is not there. To make it, with git, CMake and a C compiler:\n  dotnet build bench/Evariops.Http.AwsLc -t:BuildAwsLc");
    return 1;
}

List<(string Name, Func<ICrypto> New)> libraries = [(".NET", static () => new DotNetCrypto())];
if (OpenSslCrypto.IsThere)
    libraries.Add(("OpenSSL, directly", static () => new OpenSslCrypto()));
libraries.Add(("AWS-LC", static () => new AwsLcCrypto()));
foreach ((string name, Func<ICrypto> make) in libraries)
{
    using ICrypto one = make();
    Checks.Run(one);
}

(string Name, Func<ICrypto, Action?> Of)[] rows =
[
    ("AES-256-GCM, seal 64 bytes", static c => Seal(c, 64)),
    ("AES-256-GCM, seal 1200 bytes", static c => Seal(c, 1200)),
    ("AES-256-GCM, seal 16 KiB", static c => Seal(c, 16384)),
    ("AES-256-GCM, open 1200 bytes", static c => Open(c, 1200)),
    ("AES-256-GCM, a new key", static c => { byte[] key = new byte[ICipher.KeyLength]; return () => c.NewCipher(key).Dispose(); }),
    ("AES-256, one block", static c => { IBlock block = c.NewBlock(new byte[32]); byte[] from = new byte[16], into = new byte[16]; return () => block.Encrypt(from, into); }),
    ("HKDF-Expand-Label", static c => { byte[] secret = new byte[48], context = new byte[48], into = new byte[48]; return () => Handshake.Label(c, secret, "s hs traffic"u8, context, into); }),
    ("HMAC-SHA384, 48 bytes", static c => { byte[] key = new byte[48], text = new byte[48], into = new byte[48]; return () => c.Hmac(key, text, into); }),
    ("X25519, a key and a secret", static c => c is IHandshakeCrypto whole ? AgreeX25519(whole) : null),
    ("ML-KEM-768, encapsulate", static c => c is IHandshakeCrypto whole ? Encapsulate(whole, MLKemAlgorithm.MLKem768) : null),
    ("ML-KEM-1024, encapsulate", static c => c is IHandshakeCrypto whole ? Encapsulate(whole, MLKemAlgorithm.MLKem1024) : null),
    ("ECDSA P-384, sign", static c => c is IHandshakeCrypto whole ? Sign(whole, Identity.Web) : null),
    ("ML-DSA-87, sign", static c => c is IHandshakeCrypto whole ? Sign(whole, Identity.Strict) : null),
    ("**Connection, web**", static c => c is IHandshakeCrypto whole ? new Handshake(whole, isStrict: false, isResumed: false).Run : null),
    ("**Connection, strict**", static c => c is IHandshakeCrypto whole ? new Handshake(whole, isStrict: true, isResumed: false).Run : null),
    ("**Connection, web, resumed**", static c => c is IHandshakeCrypto whole ? new Handshake(whole, isStrict: false, isResumed: true).Run : null),
    ("**Connection, strict, resumed**", static c => c is IHandshakeCrypto whole ? new Handshake(whole, isStrict: true, isResumed: true).Run : null),
];

Console.WriteLine($".NET {Environment.Version} on {(OpenSslCrypto.IsThere ? OpenSslCrypto.Version : "the cryptography of the system")}; {AwsLc.Version}; {Environment.ProcessorCount} CPUs. Each agrees with .NET.");
foreach (int count in (int[])[1, .. threads > 1 ? [threads] : Array.Empty<int>()])
{
    Console.WriteLine($"\nIn a second, by {count} thread{(count > 1 ? "s" : "")}:\n");
    Console.WriteLine($"| {"",-31} |{string.Concat(libraries.Select(static l => $" {l.Name,17} |"))} AWS-LC / .NET |");
    Console.WriteLine($"|:{new string('-', 31)}-|{string.Concat(libraries.Select(static _ => $"{new string('-', 18)}:|"))}--------------:|");
    foreach ((string name, Func<ICrypto, Action?> of) in rows.Where(r => r.Name.Contains(only, StringComparison.OrdinalIgnoreCase)))
    {
        double[] rates = Measure(libraries, of, count);
        Console.WriteLine($"| {name,-31} |{string.Concat(rates.Select(static r => $" {(r > 0 ? r.ToString("N0") : "–"),17} |"))} {rates[^1] / rates[0],12:0.00}x |");
    }
}

return 0;

// The libraries take turns, so that a machine that warms up or has something else to do is slow for all: each has the median of its turns
static double[] Measure(List<(string Name, Func<ICrypto> New)> libraries, Func<ICrypto, Action?> of, int threads)
{
    const int Turns = 5;
    Action?[][] all = [.. libraries.Select(l => (Action?[])[.. Enumerable.Range(0, threads).Select(_ => of(l.New()))])];
    double[][] rates = [.. libraries.Select(static _ => new double[Turns])];
    foreach (Action?[] acts in all)
        Turn(acts, TimeSpan.FromMilliseconds(250)); // .NET compiles what is called often, and once more what is called more often
    for (int turn = 0; turn < Turns; turn++)
    {
        for (int i = 0; i < all.Length; i++)
            rates[i][turn] = Turn(all[i], TimeSpan.FromMilliseconds(100));
    }

    return [.. rates.Select(static r => r.Order().ElementAt(Turns / 2))];
}

static double Turn(Action?[] acts, TimeSpan time)
{
    if (acts[0] is null)
        return 0;
    long done = 0;
    bool isOver = false;
    using var start = new Barrier(acts.Length + 1);
    Thread[] threads = [.. acts.Select(act => new Thread(() =>
    {
        long mine = 0;
        start.SignalAndWait();
        while (!Volatile.Read(ref isOver))
        {
            act!();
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

static Action Seal(ICrypto crypto, int length)
{
    ICipher cipher = crypto.NewCipher(new byte[ICipher.KeyLength]);
    byte[] nonce = new byte[ICipher.Nonce], text = new byte[length], tag = new byte[ICipher.Tag], shown = new byte[5];
    return () => cipher.Seal(nonce, text, text, tag, shown);
}

static Action Open(ICrypto crypto, int length)
{
    ICipher cipher = crypto.NewCipher(new byte[ICipher.KeyLength]);
    byte[] nonce = new byte[ICipher.Nonce], kept = new byte[length], text = new byte[length], tag = new byte[ICipher.Tag], shown = new byte[5];
    cipher.Seal(nonce, kept, kept, tag, shown);
    return () =>
    {
        if (!cipher.TryOpen(nonce, kept, text, tag, shown))
            throw new CryptographicException("It does not open what it sealed.");
    };
}

static Action AgreeX25519(IHandshakeCrypto crypto)
{
    using X25519DiffieHellman key = X25519DiffieHellman.GenerateKey();
    byte[] theirs = key.ExportPublicKey(), ours = new byte[32], secret = new byte[32];
    return () => crypto.AgreeX25519(theirs, ours, secret);
}

static Action Encapsulate(IHandshakeCrypto crypto, MLKemAlgorithm algorithm)
{
    using MLKem key = MLKem.GenerateKey(algorithm);
    byte[] theirs = key.ExportEncapsulationKey(), ciphertext = new byte[algorithm.CiphertextSizeInBytes], secret = new byte[32];
    return () => crypto.Encapsulate(algorithm, theirs, ciphertext, secret);
}

static Action Sign(IHandshakeCrypto crypto, Identity identity)
{
    ISigner signer = crypto.NewSigner(identity);
    byte[] content = new byte[64 + 34 + 48], signature = new byte[4627];
    return () => signer.Sign(content, signature);
}
