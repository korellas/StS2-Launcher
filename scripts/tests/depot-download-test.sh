#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"
test_dir="$(mktemp -d)"
trap 'rm -rf "$test_dir"' EXIT
cat > "$test_dir/Check.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net9.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="$root/src/STS2Mobile/STS2Mobile.csproj" />
    <Compile Include="$root/scripts/tests/depot-download/Program.cs" />
    <Reference Include="0Harmony"><HintPath>$root/upstream/godot-export/.godot/mono/publish/arm64/0Harmony.dll</HintPath></Reference>
  </ItemGroup>
</Project>
XML
dotnet run --project "$test_dir/Check.csproj" -c Release --verbosity quiet -- "$test_dir"
