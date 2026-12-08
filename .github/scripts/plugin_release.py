"""Build the Jellyfin ZIP and add its release to the fork's plugin catalog."""

import argparse
import hashlib
import json
import re
import subprocess
from datetime import datetime, timezone
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo


def version_key(version):
    if not re.fullmatch(r"(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){3}", version):
        raise ValueError(f"Expected a four-part version, got {version!r}")
    return tuple(int(part) for part in version.split("."))


def release_notes(version, tagged):
    changelog = Path("CHANGELOG.md").read_text(encoding="utf-8")
    sections = {}
    for section in re.split(r"^## ", changelog, flags=re.MULTILINE)[1:]:
        heading, _, body = section.partition("\n")
        key = heading.split(" - ", 1)[0]
        sections[key] = re.split(r"^\[[^\]]+\]: ", body, maxsplit=1, flags=re.MULTILINE)[0].strip()
    notes = sections.get(f"[{version}]")
    if tagged and not notes:
        raise ValueError(f"Add a {version} release section to CHANGELOG.md before tagging")
    return notes or sections.get("[Unreleased]") or "See the changelog for release details."


def build(args):
    import yaml

    metadata = yaml.safe_load(Path("src/build.yaml").read_text(encoding="utf-8"))
    version = metadata["version"]
    version_key(version)
    if args.tag is not None and args.tag != version:
        raise ValueError(f"Tag {args.tag!r} must match src/build.yaml version {version!r}")
    notes = release_notes(version, args.tag is not None)

    artifact_names = metadata.pop("artifacts")
    framework = metadata.pop("framework")
    published = args.output / "build"
    args.output.mkdir(parents=True, exist_ok=True)

    subprocess.run(
        [
            "dotnet", "publish", "src/Jellyfin.Plugin.Meilisearch.csproj",
            "--configuration", "Release", "--framework", framework,
            "--output", str(published), "-p:ContinuousIntegrationBuild=true",
            f"-p:Version={version}", f"-p:AssemblyVersion={version}",
        ],
        check=True,
    )

    commit_time = subprocess.check_output(["git", "show", "-s", "--format=%ct", "HEAD"], text=True)
    timestamp = datetime.fromtimestamp(int(commit_time), timezone.utc).isoformat().replace("+00:00", "Z")
    metadata.update(timestamp=timestamp, changelog=notes, autoUpdate=False)
    archive_name = f"Meilisearch_{version}.zip"
    archive = args.output / archive_name

    # Fixed ZIP entry times allow a retry to compare the package with the uploaded asset.
    with ZipFile(archive, "w") as output:
        for name in artifact_names:
            output.writestr(ZipInfo(name), (published / name).read_bytes(), compress_type=ZIP_DEFLATED)
        output.writestr(ZipInfo("meta.json"), json.dumps(metadata, ensure_ascii=False, indent=2) + "\n",
                        compress_type=ZIP_DEFLATED)

    (args.output / "release-notes.md").write_text(notes + "\n", encoding="utf-8")
    print(f"Built {archive}")


def catalog(args):
    payload = args.archive.read_bytes()
    with ZipFile(args.archive) as archive:
        metadata = json.loads(archive.read("meta.json"))
        bad_file = archive.testzip()
        if bad_file:
            raise ValueError(f"Corrupt ZIP entry: {bad_file}")
    version = metadata["version"]
    release = {
        "version": version,
        "changelog": metadata["changelog"],
        "targetAbi": metadata["targetAbi"],
        "sourceUrl": f"https://github.com/{args.repository}/releases/download/{version}/{args.archive.name}",
        # Jellyfin's plugin installer requires an MD5 checksum in manifest.json.
        "checksum": hashlib.md5(payload, usedforsecurity=False).hexdigest(),
        "timestamp": metadata["timestamp"],
    }
    packages = json.loads(args.catalog.read_text(encoding="utf-8"))
    package = next(item for item in packages if item["guid"] == metadata["guid"])
    versions = package["versions"]
    existing = next((item for item in versions if item["version"] == version), None)
    if not args.preview:
        if existing and existing != release:
            raise ValueError(f"Catalog already has different data for {version}")
        if any(version_key(item["version"]) > version_key(version) for item in versions):
            raise ValueError(f"Catalog already has a newer version than {version}")
    if existing != release:
        package["versions"] = sorted(
            [release, *(item for item in versions if item is not existing)],
            key=lambda item: version_key(item["version"]),
            reverse=True,
        )
        for field in ("name", "overview", "description", "category", "owner", "imageUrl"):
            package[field] = metadata[field]
    args.output.write_text(json.dumps(packages, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)

    build_command = commands.add_parser("build")
    build_command.add_argument("--output", type=Path, required=True)
    build_command.add_argument("--tag")
    build_command.set_defaults(run=build)

    catalog_command = commands.add_parser("catalog")
    catalog_command.add_argument("--archive", type=Path, required=True)
    catalog_command.add_argument("--catalog", type=Path, required=True)
    catalog_command.add_argument("--output", type=Path, required=True)
    catalog_command.add_argument("--repository", required=True)
    catalog_command.add_argument("--preview", action="store_true")
    catalog_command.set_defaults(run=catalog)

    args = parser.parse_args()
    args.run(args)


if __name__ == "__main__":
    main()
