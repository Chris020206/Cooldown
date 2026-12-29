import hashlib
import secrets
import uuid
from datetime import timedelta
from functools import lru_cache

import jwt
from argon2 import PasswordHasher
from argon2.exceptions import InvalidHashError, VerificationError
from cryptography.hazmat.primitives.asymmetric.ec import SECP256R1, EllipticCurvePrivateKey
from cryptography.hazmat.primitives.serialization import (
    Encoding,
    PublicFormat,
    load_pem_private_key,
)

from .config import get_settings
from .models import now

ISSUER = "cooldown"
_hasher = PasswordHasher()


def sha256(value: str) -> str:
    return hashlib.sha256(value.encode()).hexdigest()


def hash_password(password: str) -> str:
    return _hasher.hash(password)


@lru_cache
def _dummy_hash() -> str:
    return _hasher.hash(secrets.token_urlsafe())


def verify_password(password: str, password_hash: str | None) -> bool:
    """Takes as long for an unknown account as for a known one."""
    try:
        return _hasher.verify(password_hash or _dummy_hash(), password) and password_hash is not None
    except (VerificationError, InvalidHashError):
        return False


@lru_cache
def _private_key() -> EllipticCurvePrivateKey:
    key = load_pem_private_key(get_settings().signing_key.get_secret_value().encode(), password=None)
    if not isinstance(key, EllipticCurvePrivateKey) or not isinstance(key.curve, SECP256R1):
        raise ValueError("SIGNING_KEY must be an EC P-256 private key")
    return key


def public_key_pem() -> str:
    return _private_key().public_key().public_bytes(Encoding.PEM, PublicFormat.SubjectPublicKeyInfo).decode()


def sign(audience: str, lifetime: timedelta, **claims) -> str:
    issued = now()
    payload = {"iss": ISSUER, "aud": audience, "iat": issued, "exp": issued + lifetime, **claims}
    return jwt.encode(payload, _private_key(), algorithm="ES256")


def create_access_token(user_id: uuid.UUID, device_id: uuid.UUID) -> str:
    lifetime = timedelta(minutes=get_settings().access_token_minutes)
    return sign("cooldown-api", lifetime, sub=str(user_id), device=str(device_id))


def read_access_token(token: str) -> tuple[uuid.UUID, uuid.UUID]:
    claims = jwt.decode(
        token,
        _private_key().public_key(),
        algorithms=["ES256"],
        audience="cooldown-api",
        issuer=ISSUER,
        options={"require": ["exp", "sub", "device"]},
    )
    return uuid.UUID(claims["sub"]), uuid.UUID(claims["device"])
