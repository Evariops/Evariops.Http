# Benchmarks

Both are about the cryptography of the server: what it has by .NET, which on Linux is the system's OpenSSL, against [AWS-LC](../src/Evariops.Http.AwsLc/README.md). That library has to be there, and is
made once: `dotnet msbuild src/Evariops.Http.AwsLc -t:BuildAwsLc`.

## Call by call

```sh
dotnet run --project bench/Evariops.Http.Crypto.Bench -c Release           # half a minute
dotnet run --project bench/Evariops.Http.Crypto.Bench -c Release -- 8 GCM  # by 8 threads beside the measure on one, and only these rows
```

## What a request costs

What a call costs says little of what a request does. This one starts the server with each, and asks it over the loopback:

```sh
dotnet run --project bench/Evariops.Http.Server.Bench -c Release              # some minutes
dotnet run --project bench/Evariops.Http.Server.Bench -c Release -- "64 KiB"  # one row
```

It is for Linux, with four cores or more.

- The server has one core, that its clients keep busy, and nothing else is put there. What is told is **for how long a request keeps that core busy**, the network of the kernel included, which is
  not in what a process is said to take.
- .NET goes on compiling for seconds. A row is over once five turns of each server are within 3% of each other; a question mark says that they never were: something else runs on the
  machine, or, for the strict profile, ML-DSA tries again as often as chance has it.
- HTTP/3 is asked by the QUIC of OpenSSL, in the tests of this repository, which does not keep the server busy: how many it answers in a second is the client's measure, and not the server's.
