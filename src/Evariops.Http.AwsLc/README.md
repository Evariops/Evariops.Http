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

- Linux on x64 or arm64, with glibc 2.38 or later (Ubuntu 24.04, Debian 13, RHEL 10, Azure Linux 3), or with musl. `AwsLcCryptography.IsSupported` tells whether the library is there for a system; a server that is given it where it is not does not
  start, and says so.
- For `TlsProfile.Web` and `TlsProfile.Compatible`, .NET 10 is enough, with any OpenSSL that .NET takes. .NET still reads the certificates by it, and makes the random numbers of the server.
- For `TlsProfile.Strict`, OpenSSL 3.5: .NET reads certificates of ML-DSA with that one alone.

## Making the library

The package has it. From the sources of this repository, it is made once, from those of AWS-LC at the commit that `AwsLc.targets` names. No binary of anybody else is taken:

```sh
dotnet msbuild src/Evariops.Http.AwsLc -t:BuildAwsLc
```

It is made [as AWS says to](https://github.com/aws/aws-lc/blob/main/BUILDING.md): by git, CMake, Ninja, Clang, Perl and Go, on the system that it is for. All the tests of AWS run on it, and one that
does not pass them is not kept. `-p:CMake=` and `-p:Clang=` say where these are when they are not on the path.

A library needs the glibc of the system that made it, or a later one. For your machine, that is all there is to know. A package has four, each made on its own system, as the images of .NET's SDK have them: Ubuntu 26.04 for
glibc, and Alpine for musl, both on x64 and on arm64. All are made by Clang 22 or later: with GCC, some signatures take a seventh longer. Bring them together in `artifacts/aws-lc`; `dotnet pack` says which one is
missing, asks for a later glibc, or was made by another compiler.

```sh
apt-get install git cmake ninja-build clang-22 libstdc++-15-dev golang perl   # Ubuntu 26.04, with -p:Clang=/usr/lib/llvm-22/bin/clang
apk add git cmake ninja clang22 build-base linux-headers go perl              # Alpine 3.24, with -p:Clang=/usr/lib/llvm22/bin/clang
```

Its tests are skipped where the library was not made. `EVARIOPS_CRYPTOGRAPHY=aws-lc` has all tests of the repository run by it.

AWS-LC has [its own license](https://github.com/aws/aws-lc/blob/main/LICENSE), which comes with the package.

Requirements: those above, and those of Evariops.Http.
