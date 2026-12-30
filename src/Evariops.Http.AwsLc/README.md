# Evariops.Http.AwsLc

The cryptography of [AWS-LC](https://github.com/aws/aws-lc) for the TLS of [Evariops.Http](https://github.com/Evariops/Evariops.Http), in the place of the system's OpenSSL:

```csharp
using Evariops.Http.Tls;

await using var app = new HttpServer(new HttpServerOptions { Cryptography = AwsLcCryptography.Instance });
app.Listen("https://*", certificate);
app.UseHttp3(); // it is for QUIC as well
```

Clients see no difference: the profiles are the same, and so are the certificates and their files. What changes is what a connection costs. On a core of a Ryzen 9 7950X, with
.NET 11 and OpenSSL 3.5.9:

| A core is busy for | .NET | AWS-LC |
|:--|--:|--:|
| a new connection and a small response, web | 352 µs | 168 µs |
| the same, by a session of before | 204 µs | 107 µs |
| the same, strict | 921 µs | 194 µs |
| a small response, over a kept connection | 6.8 µs | 5.9 µs |
| 64 KiB, over a kept connection | 23.3 µs | 20.8 µs |

A server whose clients come and go gains the most. One that has few of them, for long, hardly needs it. `bench/Evariops.Http.Server.Bench` measures it on your machine.

## What it takes on

**A flaw of AWS-LC is mended by a new version of this package, and by nothing else.** Your distribution renews its OpenSSL, and knows nothing of this library: follow the releases, as those of the
rest that you deploy. `AwsLcCryptography.Version` tells which one runs. It is of the main branch of AWS-LC, and not of its FIPS module.

## What it needs

- Linux on x64 or arm64, with glibc 2.27 or later, or with musl. `AwsLcCryptography.IsSupported` tells whether the library is there for a system; a server that is given it where it is not does not
  start, and says so.
- For `TlsProfile.Web` and `TlsProfile.Compatible`, .NET 10 is enough, with any OpenSSL that .NET takes. .NET still reads the certificates by it, and makes the random numbers of the server.
- For `TlsProfile.Strict`, OpenSSL 3.5: .NET reads certificates of ML-DSA with that one alone.

## Making the library

The package has it. From the sources of this repository, it is made once, from those of AWS-LC at the commit that `AwsLc.targets` names. No binary of anybody else is taken:

```sh
dotnet build src/Evariops.Http.AwsLc -t:BuildAwsLc        # for this machine: git, CMake and a C compiler
dotnet build src/Evariops.Http.AwsLc -t:BuildAwsLcForAll  # for a package: git, CMake and zig, a C compiler for every system
```

`-p:CMake=` and `-p:Zig=` say where these are when they are not on the path. What a machine makes for itself needs its glibc, or a later one: a package is of the second command.
Its tests are skipped where the library was not made. `EVARIOPS_CRYPTOGRAPHY=aws-lc` has all tests of the repository run by it.

AWS-LC has [its own license](https://github.com/aws/aws-lc/blob/main/LICENSE), which comes with the package.

Requirements: those above, and those of Evariops.Http.
