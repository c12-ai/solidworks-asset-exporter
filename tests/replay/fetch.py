"""Copy one historical export and its declared source files using read-only Data Service requests."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from hashlib import sha256
import json
from pathlib import Path
import tempfile
from urllib.parse import quote
from uuid import UUID

import httpx


def fetch(client, destination, directory, filename, expected=None):
    if (
        not filename
        or "\\" in filename
        or ":" in filename
        or any(not part or part.startswith((".", "#")) for part in filename.split("/"))
    ):
        raise ValueError("Invalid export member path")
    path = destination / directory / filename
    path.parent.mkdir(parents=True, exist_ok=True)
    digest = sha256()
    with client.stream("GET", "/files/" + quote(directory + "/" + filename)) as response:
        response.raise_for_status()
        with path.open("xb") as output:
            for chunk in response.iter_bytes():
                output.write(chunk)
                digest.update(chunk)
    if expected and (path.stat().st_size != expected["size"] or digest.hexdigest() != expected["sha256"]):
        raise ValueError(f"Export member differs from its manifest: {filename}")
    return path


def snapshot(client, root, identity, version):
    directory = f"assembly_package/{identity}/v{version}"
    report = json.loads(fetch(client, root, directory, "export-report.json").read_bytes())
    if (report["assembly_uuid"], report["assembly_version"]) != (identity, version):
        raise ValueError("Assembly identity mismatch")
    references = set(report["created_assets"] + report["reused_assets"])
    members = [(directory, item) for item in report["files"]]
    for ref in sorted(references):
        uuid, number = ref.split(":")
        if str(UUID(uuid)) != uuid or str(int(number)) != number or int(number) <= 0:
            raise ValueError("Noncanonical asset reference")
        asset = f"assets/{uuid}/v{number}"
        manifest = json.loads(fetch(client, root, asset, f"asset_{uuid}_v{number}.json").read_bytes())
        if (manifest["uuid"], manifest["version"]) != (uuid, int(number)):
            raise ValueError("Asset identity mismatch")
        members.extend((asset, item) for item in manifest["files"])

    def copy(member):
        directory, item = member
        fetch(client, root, directory, item["path"], item)

    with ThreadPoolExecutor(max_workers=4) as pool:
        list(pool.map(copy, members))
    print(f"{identity} v{version}: {len(references)} assets, {len(members)} verified files")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("url")
    parser.add_argument("uuid", type=UUID)
    parser.add_argument("version", type=int)
    parser.add_argument("output", type=Path)
    parser.add_argument("--key-file", type=Path, required=True)
    args = parser.parse_args()
    output = args.output.resolve()
    if args.version < 1 or output.exists() or Path(__file__).resolve().parents[2] in output.parents:
        parser.error("Use a positive version and a new private directory outside the repository")
    headers = {"Authorization": "Bearer " + args.key_file.read_text().strip()}
    with tempfile.TemporaryDirectory(dir=output.parent) as tmp:
        stage = Path(tmp) / "snapshot"
        with httpx.Client(base_url=args.url, trust_env=False, headers=headers, timeout=90) as client:
            snapshot(client, stage, str(args.uuid), args.version)
        stage.chmod(0o700)
        stage.rename(output)


if __name__ == "__main__":
    main()
