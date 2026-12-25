#!/bin/sh
# Run top-level C# checks from stdin against a built .NET 10 application.
# Usage after dotnet build: sh preview.sh [output-directory] < /tmp/check.cs
set -eu
output=${1:-bin/Debug/net10.0}
if [ ! -f "$output/Cohesive.Relations.dll" ]; then
    echo "Build first and pass the output directory containing Cohesive.Relations.dll." >&2
    exit 2
fi
# A library build can omit NuGet runtime dependencies required to open provider bindings.
# Use the restored graph, leaving stdin untouched for the check below.
if [ "$#" -eq 0 ]; then
    dotnet build --no-restore -p:CopyLocalLockFileAssemblies=true -v:q </dev/null
fi
export PreviewAssemblies="$(cd "$output" && pwd)"
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
cat > "$scratch/Preview.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <RestoreSources>$(MSBuildThisFileDirectory)</RestoreSources>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="$(PreviewAssemblies)/*.dll" />
  </ItemGroup>
</Project>
XML
{
    echo 'global using Cohesive.Relations.Authoring;'
    cat
} > "$scratch/Program.cs"
dotnet run --project "$scratch/Preview.csproj" --no-launch-profile
