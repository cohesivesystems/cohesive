"""Check portable links and run each package's first console sample outside the SDK tree."""
import base64
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from zipfile import ZipFile


def verify_guides(package, source, revision):
    """Compare packaged Markdown with its source, allowing only revision-pinned link rewrites."""
    root = source.parents[1]
    prefix = "https://github.com/cohesivesystems/cohesive/blob/"
    count = 0
    for name in package.namelist():
        if not name.endswith(".md"):
            continue
        original = (source / name).read_text(encoding="utf-8-sig")

        def destination(match):
            """Keep in-package links relative and resolve external paths against the repository."""
            url = match[1]
            if url.startswith(prefix + "main/"):
                target = url.removeprefix(prefix + "main/").split("#")[0]
                (root / target).resolve(strict=True)
                return "](" + url.replace(prefix + "main/", prefix + revision + "/") + ")"
            if url.startswith(("https:", "http:", "#")):
                return match[0]
            path, _, fragment = url.partition("#")
            target = (source / name).parent.joinpath(path).resolve(strict=True)
            if target.is_relative_to(source):
                local = target.relative_to(source).as_posix()
                if local not in package.namelist():
                    raise ValueError(f"{name} links to missing package file {local}")
                return match[0]
            anchor = "#" + fragment if fragment else ""
            return f"]({prefix}{revision}/{target.relative_to(root).as_posix()}{anchor})"

        expected = re.sub(r"\]\(([^)]+)\)", destination, original)
        actual = package.read(name).decode("utf-8-sig").replace("\r\n", "\n")
        if actual.rstrip("\n") != expected.rstrip("\n"):
            raise ValueError(f"Unexpected documentation change in {source.name}/{name}")
        count += 1
    return count


def run_sample(package, name, version, feed):
    """Compile and execute the first documented C# block against the requested local package."""
    guide = "docs/GETTING_STARTED.md" if name == "Cohesive.Relations" else "README.md"
    markdown = package.read(guide).decode().replace("\r\n", "\n")
    code = markdown.split("```csharp\n", 1)[1].split("\n```", 1)[0]
    with tempfile.TemporaryDirectory() as tmp:
        folder = Path(tmp)
        (folder / "Program.cs").write_text(code)
        project = folder / "Example.csproj"
        project.write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="{name}" Version="[{version}]" />
  </ItemGroup>
</Project>""")
        subprocess.run(["dotnet", "restore", "--source", feed, "-p:NuGetAudit=false"], cwd=folder, check=True)
        assets = json.loads((folder / "obj/project.assets.json").read_text())
        # NuGet may reuse a global cache entry when a local version is rebuilt.
        for identity, library in assets["libraries"].items():
            dependency, resolved = identity.split("/")
            if dependency == "Cohesive" or dependency.startswith("Cohesive."):
                artifact = feed / f"{dependency}.{resolved}.nupkg"
                digest = base64.b64encode(hashlib.sha512(artifact.read_bytes()).digest()).decode()
                if library["sha512"] != digest:
                    raise ValueError(f"Cached {identity} differs from the built package")
        result = subprocess.run(["dotnet", "run", "--no-restore"], cwd=folder, text=True,
                                stdout=subprocess.PIPE, check=False)
        expected = "LoadSummaryDto { Id = load-42, Status = Ready, Amount = 125 }" if name == "Cohesive.Relations" else "True"
        if result.returncode or result.stdout.strip().splitlines()[-1:] != [expected]:
            raise ValueError(f"{name} sample failed: {result.stdout}")


def check(feed, version):
    """Verify the built nupkgs without referencing any checkout projects in the consumer."""
    for area in ("Relations", "Transitions", "Processes"):
        name = "Cohesive." + area
        with ZipFile(feed / f"{name}.{version}.nupkg") as package:
            manifest = ET.fromstring(package.read(name + ".nuspec"))
            if manifest.findtext(".//{*}readme") != "README.md" or "README.md" not in package.namelist():
                raise ValueError(f"Missing package README for {name}")
            revision = manifest.find(".//{*}repository").get("commit", "main")
            count = verify_guides(package, Path(__file__).resolve().parents[1] / "src" / name, revision)
            run_sample(package, name, version, feed)
            print(f"{name} passed {count} guide checks and its console example", flush=True)

    # Exercise the offline decision example through its actual package dependencies.
    name = "Cohesive.Transitions.Assurance"
    with ZipFile(feed / f"{name}.{version}.nupkg") as package:
        run_sample(package, name, version, feed)
        print(f"{name} passed its console example", flush=True)


if __name__ == "__main__":
    check(Path(sys.argv[1]).resolve(), sys.argv[2])
