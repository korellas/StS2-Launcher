#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"
test_dir="$(mktemp -d)"
trap 'rm -rf "$test_dir"' EXIT
cat > "$test_dir/Check.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net9.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
  <ItemGroup>
    <Compile Include="$root/src/STS2Mobile/Steam/CloudWriteQueue.cs" />
  </ItemGroup>
</Project>
XML
cat > "$test_dir/Program.cs" <<'CS'
using STS2Mobile.Steam;

using var started = new ManualResetEventSlim();
using var release = new ManualResetEventSlim();
using var queue = new CloudWriteQueue();
queue.Enqueue(() =>
{
    started.Set();
    release.Wait();
});
try
{
    if (!started.Wait(2000))
        throw new Exception("Writer did not start");
    try
    {
        await queue.FlushAsync(50);
        throw new Exception("Flush returned during an active write");
    }
    catch (TimeoutException) { }
}
finally
{
    release.Set();
}

bool done = false;
queue.Enqueue(() => throw new IOException());
queue.Enqueue(() => done = true);
await queue.FlushAsync();
if (!done)
    throw new Exception("Lost writes after timeout or failed action");
Console.WriteLine("PASS in-flight write, timeout, failure and queue reuse");

namespace STS2Mobile
{
    static class PatchHelper
    {
        public static void Log(string message) => Console.WriteLine(message);
    }
}
CS
dotnet run --project "$test_dir/Check.csproj" --verbosity quiet
