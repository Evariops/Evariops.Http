# Evariops.Http.AwsLc

The cryptography of [AWS-LC](https://github.com/aws/aws-lc) for the TLS of [Evariops.Http](https://github.com/Evariops/Evariops.Http), in the place of the system's own, OpenSSL on Linux and CNG on Windows:

```csharp
using Evariops.Http.Tls;

await using var app = new HttpServer(new HttpServerOptions { Cryptography = AwsLcCryptography.Instance });
app.Listen("https://*", TlsKeyExchanges.X25519MLKem768, certificate);
app.UseHttp3(); // it is for QUIC as well
```

Clients see no difference: the key exchanges are the same, and so are the certificates and their files. What changes is what a connection costs. On a core of a Ryzen 9 7950X, with
.NET 11 and OpenSSL 3.5.9:

| A core is busy for | .NET | AWS-LC |
|:--|--:|--:|
| a new connection and a small response, by X25519MLKEM768 and P-384 | 352 µs | 168 µs |
| the same, by a session of before | 204 µs | 107 µs |
| the same, by MLKEM1024 and ML-DSA-87 | 921 µs | 194 µs |
| a small response, over a kept connection | 6.8 µs | 5.9 µs |
| 64 KiB, over a kept connection | 23.3 µs | 20.8 µs |

A server whose clients come and go gains the most. One that has few of them, for long, hardly needs it. `bench/Evariops.Http.Server.Bench` measures it on your machine.

## What it takes on

**A flaw of AWS-LC is mended by a new version of this package, and by nothing else.** Your distribution renews its OpenSSL, and knows nothing of this library: follow the releases, as those of the
rest that you deploy. `AwsLcCryptography.Version` tells which one runs. It is of the main branch of AWS-LC, and not of its FIPS module.

## What it needs

- Linux on x64 or arm64, with glibc 2.38 or later (Ubuntu 24.04, Debian 13, RHEL 10, Azure Linux 3), or with musl; or Windows 11 24H2 or Server 2025, on x64 or arm64, where nothing else has to be installed.
  `AwsLcCryptography.IsSupported` tells whether the library is there for a system; a server that is given it where it is not does not
  start, and says so.
- .NET 10 is enough for all of the key exchanges, with any OpenSSL that .NET takes. .NET still reads the certificates by it, and makes the random numbers of the server.
- For a certificate of ML-DSA, OpenSSL 3.5 on Linux, or an up-to-date Windows: .NET reads those with these alone.

## Making the library

The package has it. From the sources of this repository, it is made once, from those of AWS-LC at the commit that `AwsLc.targets` names. No binary of anybody else is taken:

```sh
dotnet msbuild src/Evariops.Http.AwsLc -t:BuildAwsLc
```

It is made [as AWS says to](https://github.com/aws/aws-lc/blob/main/BUILDING.md): by git, CMake, Ninja, Clang, Perl and Go, on the system that it is for. All the tests of AWS run on it, and one that
does not pass them is not kept. `-p:CMake=` and `-p:Clang=` say where these are when they are not on the path.

A library of Linux needs the glibc of the system that made it, or a later one. For your machine, that is all there is to know. A package has six, each made on its own system: Ubuntu 26.04 for glibc and Alpine for musl, as the images
of .NET's SDK have them, and Windows, all on x64 and on arm64. Those of Linux are made by Clang 22 or later: with GCC, some signatures take a seventh longer. Those of Windows are made by the `clang-cl` of Visual Studio. Bring them together in `artifacts/aws-lc`; `dotnet pack` says which one is
missing, asks for a later glibc, was made by another compiler, or needs the C++ runtime of Microsoft, which not everybody has.

```sh
apt-get install git cmake ninja-build clang-22 libstdc++-15-dev golang perl   # Ubuntu 26.04, with -p:Clang=/usr/lib/llvm-22/bin/clang
apk add git cmake ninja clang22 build-base linux-headers go perl              # Alpine 3.24, with -p:Clang=/usr/lib/llvm22/bin/clang
```

On Windows, it takes the same tools, NASM on x64, and Visual Studio 2026 with its C++ and its Clang. Run it in a developer prompt of the processor that it is for, x64 or arm64. No library was made there yet.

Its tests, `tests/Evariops.Http.AwsLc.Tests`, are skipped where the library was not made. `EVARIOPS_CRYPTOGRAPHY=aws-lc` has all tests of the repository run by it, and fail without it.

A library of another version than that of `AwsLc.targets` is not taken: the sizes and the numbers that this calls it with are of that version.

AWS-LC has [its own license](https://github.com/aws/aws-lc/blob/main/LICENSE), which comes with the package.

Requirements: those above, and those of Evariops.Http.
