"""Integration case. Run via run.sh so the process starts with isolated paths and credentials."""

import contextlib
import hashlib
import json
import os
from pathlib import Path
import socket
import subprocess
import threading
import time
from xml.etree import ElementTree

import httpx
import pytest
import uvicorn

from app import assembly_preflights, db, sinan, slot_baselines
from app.main import app
from app.schema_native import install_native_schemas
from app.schema_asset_native import install_nas_asset_schemas
from test_assembly_slot_rules import activate, publish_formal
from test_auth import environment as environment


def install_rules():
    with contextlib.closing(db.connect()) as conn, conn:
        native = {r["family"]: r["id"] for r in install_native_schemas(conn)}
        options = dict(
            workspace_content_id=native["workspace-content"],
            workspace_design_tasks_id=native["workspace-design-tasks"],
            baseline_name="Replay NAS",
        )
        plan = install_nas_asset_schemas(conn, **options)
        baseline = install_nas_asset_schemas(
            conn, dry_run=False, expected_plan_hash=plan["planHash"], **options
        )
        activate(conn, publish_formal(conn, baseline["baseline"]))


def local_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


@contextlib.contextmanager
def services(root, monkeypatch):
    repo = Path(os.environ["DATA_REPO"])
    port = local_port()
    url = f"http://127.0.0.1:{port}"
    monkeypatch.setenv("WANXIANG_DATA_SERVICE_URL", url)
    monkeypatch.setenv("WANXIANG_DATA_SERVICE_API_KEY", "local-replay")
    monkeypatch.setenv("WANXIANG_ASSEMBLY_PROVIDER_API_TOKEN", "isolated-provider")
    server = uvicorn.Server(
        uvicorn.Config(app, host="127.0.0.1", port=0, lifespan="off", log_level="warning")
    )
    thread = threading.Thread(target=server.run, daemon=True)
    worker = assembly_preflights.PreflightWorker()
    (root / "nas").mkdir()
    process = subprocess.Popen(
        [
            repo / ".venv/bin/python",
            "-m",
            "uvicorn",
            "app.main:app",
            "--host",
            "127.0.0.1",
            "--port",
            str(port),
            "--lifespan",
            "off",
            "--log-level",
            "warning",
        ],
        cwd=root,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
        env=dict(
            os.environ,
            PYTHONPATH=str(repo),
            DATA_ROOT=str(root / "nas"),
            API_KEYS='{"local-replay":"probe"}',
            LOG_DIR=str(root / "log"),
        ),
    )
    try:
        thread.start()
        worker.start()
        for _ in range(100):
            if process.poll() is not None:
                raise RuntimeError("Data Service stopped")
            if server.started:
                try:
                    response = httpx.get(
                        url + "/list/",
                        headers={"Authorization": "Bearer local-replay"},
                        trust_env=False,
                        timeout=1,
                    )
                    response.raise_for_status()
                    break
                except httpx.ConnectError:
                    pass
            time.sleep(0.1)
        else:
            raise TimeoutError("Services did not become ready")
        yield str(port), str(server.servers[0].sockets[0].getsockname()[1])
    finally:
        worker.stop()
        server.should_exit = True
        thread.join(5)
        process.terminate()
        process.wait(timeout=10)


def replay(ports, omit="-"):
    output = subprocess.check_output(
        ["mono", "Replay.exe", os.environ["SNAPSHOT"], *ports, omit], text=True, timeout=600
    )
    result = json.loads(output.strip())
    print({key: value for key, value in result.items() if key != "failure"}, flush=True)
    assert not result["failure"], result["failure"]
    return result


def fingerprints(directory):
    result = {}
    for file in directory.rglob("*"):
        if file.is_file():
            with file.open("rb") as stream:
                result[file.relative_to(directory)] = hashlib.file_digest(stream, "sha256").hexdigest()
    return result


def events(subject):
    delivered = []

    def receive(raw):
        item = json.loads(raw)
        assert item["subject_id"] == subject
        assert item["project_id"] == "prj-tlc-001"
        delivered.append((item["event_type"], item["status"]))
        return 201

    while sinan.dispatch(receive):
        pass
    print("Local Sinan sink:", delivered, flush=True)
    return delivered


@pytest.mark.usefixtures("environment")
def test_real_export(monkeypatch, tmp_path):
    source = Path(os.environ["SNAPSHOT"])
    assert not any(p.is_symlink() for p in source.rglob("*")), "Snapshots must contain plain files only"
    (report_path,) = source.glob("assembly_package/*/v*/export-report.json")
    report = json.loads(report_path.read_bytes())
    uid, version = report["assembly_uuid"], report["assembly_version"]
    refs = set(report["created_assets"] + report["reused_assets"])
    xml = report_path.with_name(f"assembly_{uid}_v{version}.xml")
    used = {node.get("asset_id") for node in ElementTree.parse(xml).iter() if node.get("asset_id")}
    assert used and used <= refs
    destination = tmp_path / "nas" / report_path.parent.relative_to(source)
    expected = os.environ["EXPECTED"]
    subject = f"{uid}:v{version}"
    print(f"{uid} v{version}, {len(refs)} assets, rules={os.environ['RULES']}, expected={expected}")
    if os.environ["RULES"] == "formal":
        install_rules()
    with services(tmp_path, monkeypatch) as ports:
        if expected == "pass":
            # Leave one exact dependency out of the first batch. Never modify the export.
            missing = sorted(used)[0]
            denied = replay(ports, missing)
            assert denied["created"] == len(refs) - 1
            assert denied["verdict"] == "reject" and not denied["archive"] and not denied["job"]
            assert not destination.exists()
            with contextlib.closing(db.connect()) as conn:
                findings = json.loads(
                    conn.execute("SELECT report_json FROM assembly_preflights").fetchone()[0]
                )
                assert any(f["code"] == "missing_exact_manifest" for f in findings["findings"])
                assert not conn.execute("SELECT 1 FROM assembly_slot_jobs").fetchone()
            assert events(subject) == [("assembly.preflight", "rejected")]

        result = replay(ports)
        assert result["verdict"] == expected
        if expected != "pass":
            assert result["created"] == len(refs) and not result["archive"] and not result["job"]
            assert not destination.exists()
            with contextlib.closing(db.connect()) as conn:
                report_json = conn.execute("SELECT report_json FROM assembly_preflights").fetchone()[0]
                assert not conn.execute("SELECT 1 FROM assembly_slot_jobs").fetchone()
                print("Findings:", sorted({f["code"] for f in json.loads(report_json)["findings"]}))
            status = "rejected" if expected == "reject" else expected
            assert events(subject) == [("assembly.preflight", status)]
            return

        assert result["created"] == 1 and result["reused"] == len(refs) - 1
        assert result["archive"] == f"assembly_package/{uid}/v{version}" and result["job"]
        original = fingerprints(report_path.parent)
        assert fingerprints(destination) == original
        print(f"{len(original)} assembly files match the local export")
        assert slot_baselines.process_once()
        with contextlib.closing(db.connect()) as conn:
            state = conn.execute(
                "SELECT state FROM assembly_slot_jobs WHERE id=?", (result["job"],)
            ).fetchone()[0]
            assert state == "completed", state
        assert events(subject) == [
            ("assembly.preflight", "succeeded"),
            ("assembly.upload", "succeeded"),
            ("assembly.slot_parse", "succeeded"),
        ]
        repeat = replay(ports)
        assert repeat["error"] == "assembly_version_conflict" and repeat["reused"] == len(refs)
        assert not repeat["archive"] and not repeat["job"] and fingerprints(destination) == original
        assert events(subject) == [("assembly.preflight", "rejected")]
