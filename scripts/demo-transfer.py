"""Local integration smoke test. Requires two separate, disposable PostgreSQL databases."""
import base64
import hashlib
import hmac
import json
import os
from pathlib import Path
import secrets
import subprocess
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from uuid import uuid4

ROOT = Path(__file__).resolve().parents[1] / "Distributed Payment Processing System"
ISSUER, AUDIENCE = "local-demo", "transfer-api"
WALLET, TRANSFER = "http://127.0.0.1:5082", "http://127.0.0.1:5081"
DOTNET = os.environ.get("DOTNET_HOST_PATH", "dotnet")


def base64url(data):
    return base64.urlsafe_b64encode(data).rstrip(b"=")


def jwt(subject, key, *, expiry=None):
    claims = {"sub": subject, "iss": ISSUER, "aud": AUDIENCE,
              "exp": expiry if expiry is not None else int(time.time()) + 600}
    parts = [base64url(json.dumps(value).encode()) for value in ({"alg": "HS256", "typ": "JWT"}, claims)]
    signing_input = b".".join(parts)
    signature = hmac.new(key.encode(), signing_input, hashlib.sha256).digest()
    return (signing_input + b"." + base64url(signature)).decode()


def request(method, url, expected, body=None, headers=None):
    headers = dict(headers or {})
    data = None
    if body is not None:
        data = json.dumps(body).encode()
        headers["Content-Type"] = "application/json"
    try:
        with urlopen(Request(url, data, headers, method=method), timeout=5) as response:
            status, raw = response.status, response.read()
    except HTTPError as error:
        status, raw = error.code, error.read()
    if status != expected:
        raise AssertionError(f"{method} {url}: expected {expected}, got {status}: {raw[:500]}")
    return json.loads(raw) if raw else None


def wait_ready(process, url, expected):
    deadline = time.monotonic() + 30
    while time.monotonic() < deadline:
        if process.poll() is not None:
            raise RuntimeError(f"Service exited with {process.returncode}")
        try:
            request("GET", url, expected)
            return
        except (URLError, TimeoutError):
            time.sleep(.25)
    raise RuntimeError(f"Service did not start: {url}")


def main():
    wallet_db = os.environ["ConnectionStrings__WalletDemoDatabase"]
    transfer_db = os.environ["ConnectionStrings__TransferDemoDatabase"]
    if wallet_db == transfer_db:
        raise ValueError("Use separate disposable Wallet and Transfer databases")
    sender, recipient, owner, recipient_owner, stranger = (str(uuid4()) for _ in range(5))
    key, signing_key = secrets.token_hex(32), secrets.token_hex(32)
    wallet_headers = {"X-Wallet-Service-Key": key}
    auth = lambda user, signing=signing_key: {"Authorization": "Bearer " + jwt(user, signing)}
    base_env = {**os.environ, "ASPNETCORE_ENVIRONMENT": "Development", "DOTNET_ENVIRONMENT": "Development"}
    # Eliminate configuration that could make the local JWT mode ambiguous.
    base_env.pop("Jwt__Authority", None)
    wallet_env = {**base_env, "ConnectionStrings__WalletDatabase": wallet_db, "Wallet__ServiceKey": key}
    transfer_env = {**base_env, "ConnectionStrings__TransferDatabase": transfer_db,
                    "Wallet__ServiceKey": key, "Wallet__BaseUrl": WALLET,
                    "Jwt__Issuer": ISSUER, "Jwt__Audience": AUDIENCE,
                    "Jwt__DevelopmentSigningKey": signing_key,
                    f"AccountOwners__{sender}": owner, f"AccountOwners__{recipient}": recipient_owner}
    with tempfile.TemporaryDirectory(prefix="payment-demo-") as directory:
        processes = []
        logs = []
        def start(project, url, env):
            assembly = ROOT / project / "bin" / "Debug" / "net10.0" / (Path(project).name + ".dll")
            if not assembly.is_file():
                raise RuntimeError(f"Build Debug solution first; missing {assembly}")
            logfile = Path(directory) / (assembly.stem + ".log")
            with logfile.open("wb") as stream:
                process = subprocess.Popen([DOTNET, str(assembly), "--urls", url], cwd=ROOT,
                                           env=env, stdout=stream, stderr=subprocess.STDOUT)
            processes.append(process)
            logs.append(logfile)
            return process

        def balance(account):
            return request("GET", f"{WALLET}/accounts/{account}", 200, headers=wallet_headers)

        def wait_status(transfer_id, expected):
            deadline = time.monotonic() + 30
            while time.monotonic() < deadline:
                result = request("GET", f"{TRANSFER}/transfers/{transfer_id}", 200, headers=auth(owner))
                if result["status"] == expected:
                    return result
                if result["status"] in {"Rejected", "Failed", "Cancelled", "Succeeded"}:
                    raise AssertionError(f"Unexpected terminal status: {result['status']}")
                time.sleep(.25)
            raise AssertionError(f"Transfer did not reach {expected}")

        try:
            w = start("Wallet/Wallet.Api", WALLET, wallet_env)
            wait_ready(w, WALLET + "/health", 200)
            for account in sender, recipient:
                request("PUT", f"{WALLET}/accounts/{account}", 200, {"currency": "RUB"}, wallet_headers)
            request("PUT", f"{WALLET}/accounts/{sender}/operations/{uuid4()}/credit", 200,
                    {"amount": 100, "currency": "RUB"}, wallet_headers)
            t = start("Transfer/Transfer.Api", TRANSFER, transfer_env)
            wait_ready(t, f"{TRANSFER}/transfers/{uuid4()}", 401)
            command = {"senderAccountId": sender, "recipientAccountId": recipient,
                       "idempotencyKey": str(uuid4()), "amount": 30, "currency": "RUB"}
            endpoint = TRANSFER + "/transfers"
            request("POST", endpoint, 401, command)
            request("POST", endpoint, 401, command, auth(owner, secrets.token_hex(32)))
            request("POST", endpoint, 401, command, auth("not-a-guid"))
            request("POST", endpoint, 403, command, auth(stranger))
            request("POST", endpoint, 400, {**command, "amount": -1}, auth(owner))
            created = request("POST", endpoint, 201, command, auth(owner))
            transfer_id = created["id"]
            assert request("POST", endpoint, 201, command, auth(owner))["id"] == transfer_id
            request("POST", endpoint, 409, {**command, "amount": 31}, auth(owner))
            request("GET", endpoint + "/" + transfer_id, 404, headers=auth(stranger))
            request("GET", endpoint + "/" + transfer_id, 200, headers=auth(recipient_owner))
            request("GET", endpoint + "/" + str(uuid4()), 404, headers=auth(owner))
            wait_status(transfer_id, "Succeeded")
            assert balance(sender)["balance"] == 70 and balance(recipient)["balance"] == 30
            assert balance(sender)["reservedBalance"] == 0
            rejected = request("POST", endpoint, 201, {**command, "idempotencyKey": str(uuid4()), "amount": 71}, auth(owner))
            wait_status(rejected["id"], "Rejected")
            assert balance(sender)["balance"] == 70 and balance(recipient)["balance"] == 30
            print("PASS: JWT, account ownership, validation, replay, conflict, private status, rejected transfer, balances 70/30")
            consumer = os.environ.get("KafkaDemoConsumer")
            if consumer:
                # The demo topic must be fresh. Read while the Transfer host
                # is still alive so the relay has time to acknowledge all rows.
                result = subprocess.run([
                    consumer, "--bootstrap-server", os.environ["Kafka__BootstrapServers"],
                    "--topic", os.environ.get("Kafka__Topic", "transfer.status.v1"),
                    "--from-beginning", "--max-messages", "8", "--timeout-ms", "30000",
                    "--formatter-property", "print.key=true",
                ], capture_output=True, text=True, timeout=45, check=True)
                events = []
                for line in result.stdout.splitlines():
                    key_text, value = line.split("\t", 1)
                    event = json.loads(value)
                    assert key_text == event["transferId"]
                    assert set(event) == {"schemaVersion", "eventId", "transferId",
                                          "transferVersion", "status", "occurredAt"}
                    assert event["schemaVersion"] == 1
                    events.append(event)
                assert len(events) == 8 and len({e["eventId"] for e in events}) == 8
                for transfer, expected in [(transfer_id, ["Created", "Processing", "FundsReserved",
                                                            "FundsDebited", "Succeeded"]),
                                           (rejected["id"], ["Created", "Processing", "Rejected"])]:
                    actual = [e for e in events if e["transferId"] == transfer]
                    assert [e["status"] for e in actual] == expected
                    versions = [e["transferVersion"] for e in actual]
                    assert versions == sorted(set(versions))
                print("PASS: Kafka delivered 8 transfer events with stable IDs, keys and versions")
        except Exception:
            for logfile in logs:
                print(logfile.name, logfile.read_text(errors="replace")[-6000:])
            raise
        finally:
            for process in reversed(processes):
                if process.poll() is None:
                    process.terminate()
                    try:
                        process.wait(timeout=10)
                    except subprocess.TimeoutExpired:
                        process.kill()
                        process.wait()


if __name__ == "__main__":
    main()
