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
