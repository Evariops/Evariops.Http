# Benchmarks

## The cryptography: what the server has, and AWS-LC

The server has its algorithms from `System.Security.Cryptography`, which on Linux is the system's OpenSSL. `Evariops.Http.Crypto.Bench` measures that against
[AWS-LC](https://github.com/aws/aws-lc), which `Evariops.Http.AwsLc` calls directly. Nothing in `src` uses either project.

```sh
dotnet build bench/Evariops.Http.AwsLc -t:BuildAwsLc             # once: makes the library
dotnet run --project bench/Evariops.Http.Crypto.Bench -c Release  # about a minute
```

The first command fetches the sources of AWS-LC at the commit that the project file names, and compiles them for this machine into `artifacts/aws-lc`. No binary of anybody
else is taken. It needs git, CMake and a C compiler, and about half a gigabyte; `-p:CMake=/path/to/cmake` says where CMake is when it is not on the path. A plain build of
the solution does none of this.

| Platform | The library | |
|:--|:--|:--|
| Linux, x64 | `libawslc.so` | tried, with GCC 16 |
| Linux, arm64 | `libawslc.so` | the same commands, not tried |
| macOS | `libawslc.dylib` | the same commands, not tried |
| Windows | `awslc.dll` | needs Visual C++ and NASM, not tried |

The second command takes how many threads to run beside the measure on one, half of the CPUs unless told, and a part of the names of the rows:

```sh
dotnet run --project bench/Evariops.Http.Crypto.Bench -c Release -- 8 GCM
```

### How to read it

- **.NET** is what the server has, by the same calls. **OpenSSL, directly** is the same library without .NET between, and with what can be kept from one call to the next
  kept. What it gains over .NET comes of the way to the library, and only what AWS-LC gains over it comes of the library. It is there for what is quick enough for the way to
  count, and on Linux alone.
- **Connection** is all the cryptography of one over TCP, from the hello of the client to its sessions, for both profiles. There is no network, no parsing and no request in
  it: a server gains less than these rows do.
- Before anything is measured, each library has to agree with .NET: what one seals the other opens, what was changed is refused, and secrets and signatures are checked.

## The server, by whose cryptography it has

What a call costs says little of what a request does. `Evariops.Http.Server.Bench` compiles the server from its own sources, as they are, with types named `AesGcm`, `HKDF` or
`MLKem` that C# finds before those of .NET. The same server runs so with any of the three, chosen as it starts, and is asked over the loopback:

```sh
dotnet run --project bench/Evariops.Http.Server.Bench -c Release              # some minutes
dotnet run --project bench/Evariops.Http.Server.Bench -c Release -- "64 KiB"  # one row
```

It is for Linux, with four cores or more, and wants the library of above.

- The server has one core, that its clients keep busy, and nothing else is put there. What is told is **for how long a request keeps that core busy**, the network of the kernel included, which is
  not in what a process is said to take.
- **OpenSSL, directly** has the records and the secrets so. Signatures and exchanges of keys are .NET's there, for OpenSSL is slow at these by itself.
- .NET goes on compiling for seconds. A row is over once five turns of each server are within 3% of each other; a question mark says that they never were: something else runs on the
  machine, or, for the strict profile, ML-DSA tries again as often as chance has it.
- HTTP/3 is asked by the QUIC of OpenSSL, in the tests of this repository, which does not keep the server busy: how many it answers in a second is the client's measure, and not the server's.
