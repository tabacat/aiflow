#!/usr/bin/env python3
"""Makes vectors.json and the examples of pair and session, without the code of aiflow.

    pip install cryptography
    python make-vectors.py

It is a second implementation of the rules in ../../README.md: the tests of aiflow check their code against its output.
All keys here are test keys. Each run makes new ones.
"""
import base64
import hashlib
import hmac
import json
import os
import pathlib

from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from cryptography.hazmat.primitives.kdf.hkdf import HKDF

HERE = pathlib.Path(__file__).parent
PROTOCOL = "aiflow-node-v2"
ORIGIN = "https://aiflow.example.com"


def b64(data):
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


def transcript(label, *fields):
    out = b""
    for field in (PROTOCOL, label, *fields):
        data = field.encode()
        out += len(data).to_bytes(4, "big") + data
    return out


def hkdf(secret, salt, info):
    return HKDF(hashes.SHA256(), 32, salt, info.encode()).derive(secret)


def new_key():
    return ec.generate_private_key(ec.SECP256R1())


def spki(key):
    return key.public_key().public_bytes(serialization.Encoding.DER, serialization.PublicFormat.SubjectPublicKeyInfo)


def pem(key):
    return key.public_key().public_bytes(
        serialization.Encoding.PEM, serialization.PublicFormat.SubjectPublicKeyInfo).decode()


def private(key):
    return b64(key.private_bytes(
        serialization.Encoding.DER, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))


def key_id(key):
    return b64(hashlib.sha256(spki(key)).digest())


def sign(key, data):
    return b64(key.sign(data, ec.ECDSA(hashes.SHA256())))


def mac(key, data):
    return b64(hmac.new(key, data, hashlib.sha256).digest())


def write(name, value):
    (HERE / name).write_bytes((json.dumps(value, indent=2, ensure_ascii=False) + "\n").encode())


node, server = new_key(), new_key()
node_id, server_id = key_id(node), key_id(server)

# the code
code = "7K3M9QX0V1TRB2HZ"
pairing_id = b64(hkdf(code.encode(), PROTOCOL.encode(), "pairing-id"))
mac_key = hkdf(code.encode(), PROTOCOL.encode(), "pairing-mac")

# pair
pair = {
    "pairing_id": pairing_id,
    "origin": ORIGIN,
    "public_key": pem(node),
    "name": "Ноутбук",
    "plugin_version": "1.2.3",
    "nonce": b64(os.urandom(32)),
}
pair["signature"] = sign(node, transcript("pair-signature", *pair.values()))
pair["mac"] = mac(mac_key, transcript("pair-request", *pair.values()))
pair_answer = {"server_key": pem(server), "node_id": node_id}
pair_answer["mac"] = mac(mac_key, transcript("pair-answer", *pair.values(), *pair_answer.values()))
pair_refusal = {"error": "revoked", "message": "The key of this computer was revoked."}
pair_refusal["mac"] = mac(mac_key, transcript("pair-refusal", *pair.values(), "403", *pair_refusal.values()))

# session
node_ephemeral, server_ephemeral = new_key(), new_key()
session = {"node_id": node_id, "ephemeral_key": b64(spki(node_ephemeral))}
session["signature"] = sign(node, transcript("session-request", ORIGIN, server_id, *session.values()))
session_answer = {
    "session_id": b64(os.urandom(32)),
    "ephemeral_key": b64(spki(server_ephemeral)),
    "expires_at": "2026-12-26T13:00:00Z",
}
answer_transcript = transcript("session-answer", ORIGIN, server_id, *session.values(), *session_answer.values())
session_answer["signature"] = sign(server, answer_transcript)
session_refusal = {"error": "revoked", "message": "The key of this computer was revoked."}
session_refusal["signature"] = sign(
    server, transcript("session-refusal", ORIGIN, server_id, *session.values(), "403", *session_refusal.values()))
secret = node_ephemeral.exchange(ec.ECDH(), server_ephemeral.public_key())
salt = hashlib.sha256(answer_transcript).digest()
to_server, to_node = hkdf(secret, salt, "node-to-server"), hkdf(secret, salt, "server-to-node")

# sealed bodies
method, path, request_id = "POST", "/node/v2/commands/poll", b64(os.urandom(32))
where = (method, path, session_answer["session_id"], request_id)
request_body, answer_body = '{"wait":25}', '{"commands":[]}'


def seal(key, associated, body):
    nonce = os.urandom(12)
    return b64(nonce + AESGCM(key).encrypt(nonce, body.encode(), associated))


def messages(key):
    """Two messages of one side of a WebSocket that was opened with the same session and request id."""
    return [seal(key, transcript("sealed-message", where[2], where[3], str(number)), body)
            for number, body in enumerate(['{"type":"a"}', '{"type":"b"}'])]


write("vectors.json", {
    "pairing_code": {"typed": "7k3m-9qxo vltr-b2hz", "normalized": code, "pairing_id": pairing_id, "mac_key": b64(mac_key)},
    "pair": {"request": pair, "response": pair_answer, "refusal_status": 403, "refusal": pair_refusal},
    "session": {
        "origin": ORIGIN,
        "server_key": pem(server),
        "server_id": server_id,
        "node_key": pem(node),
        "node_ephemeral_private": private(node_ephemeral),
        "server_ephemeral_private": private(server_ephemeral),
        "request": session,
        "response": session_answer,
        "refusal_status": 403,
        "refusal": session_refusal,
        "node_to_server_key": b64(to_server),
        "server_to_node_key": b64(to_node),
    },
    "sealed": {
        "method": method,
        "path": path,
        "session_id": session_answer["session_id"],
        "request_id": request_id,
        "request_body": request_body,
        "request": seal(to_server, transcript("sealed-request", *where), request_body),
        "status": 200,
        "answer_body": answer_body,
        "answer": seal(to_node, transcript("sealed-answer", *where, "200"), answer_body),
        "node_messages": messages(to_server),
        "server_messages": messages(to_node),
    },
})
write("../pair.request.example.json", pair)
write("../pair.response.example.json", pair_answer)
write("../pair-refusal.example.json", pair_refusal)
write("../session.request.example.json", session)
write("../session.response.example.json", session_answer)
write("../session-refusal.example.json", session_refusal)
