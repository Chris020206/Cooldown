"""Needs PostgreSQL in TEST_DATABASE_URL and stripe-mock in STRIPE_MOCK_URL. See README.md."""

import os
import re
import uuid

import pytest
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.hazmat.primitives.serialization import Encoding, NoEncryption, PrivateFormat

os.environ.update(
    ENVIRONMENT="test",
    DATABASE_URL=os.environ["TEST_DATABASE_URL"],
    SIGNING_KEY=ec.generate_private_key(ec.SECP256R1())
    .private_bytes(Encoding.PEM, PrivateFormat.PKCS8, NoEncryption())
    .decode(),
    SITE_URL="https://cooldown.test",
    STRIPE_SECRET_KEY="sk_test_123",
    STRIPE_WEBHOOK_SECRET="whsec_test",
    STRIPE_PRICE_ID="price_123",
    STRIPE_API_BASE=os.environ["STRIPE_MOCK_URL"],
)

from alembic import command  # noqa: E402
from alembic.config import Config  # noqa: E402
from fastapi.testclient import TestClient  # noqa: E402
from sqlalchemy import text  # noqa: E402
from sqlalchemy.orm import Session  # noqa: E402

from app import accounts  # noqa: E402
from app.db import get_engine  # noqa: E402
from app.main import app  # noqa: E402
from app.models import Base  # noqa: E402

EMAIL = "player@example.com"
PASSWORD = "correct horse battery"


@pytest.fixture(scope="session", autouse=True)
def database():
    with get_engine().begin() as connection:
        connection.execute(text("drop schema public cascade; create schema public"))
    command.upgrade(Config("alembic.ini"), "head")
    command.check(Config("alembic.ini"))


@pytest.fixture(autouse=True)
def clean_tables(database):
    with get_engine().begin() as connection:
        connection.execute(text(f"truncate {', '.join(Base.metadata.tables)} cascade"))


@pytest.fixture
def db():
    with Session(get_engine(), expire_on_commit=False) as session:
        yield session


@pytest.fixture
def client():
    with TestClient(app) as test_client:
        yield test_client


@pytest.fixture(autouse=True)
def mails(monkeypatch):
    sent: list[tuple[str, str, str]] = []
    monkeypatch.setattr(accounts, "send_mail", lambda *mail: sent.append(mail))
    return sent


class Api:
    """The steps a person takes in the app."""

    def __init__(self, client, mails):
        self.client, self.mails = client, mails

    def code(self) -> str:
        return re.search(r"\d{8}", self.mails[-1][2]).group()

    def register(self, email=EMAIL, password=PASSWORD):
        return self.client.post("/v1/auth/register", json={"email": email, "password": password})

    def verify(self, code=None, email=EMAIL, password=PASSWORD):
        body = {"email": email, "password": password, "code": code or self.code()}
        return self.client.post("/v1/auth/verify", json=body)

    def login(self, device="a", email=EMAIL, password=PASSWORD, **extra):
        body = {"email": email, "password": password, "device_id": device * 32, "device_name": f"PC {device}"}
        return self.client.post("/v1/auth/login", json=body | extra)

    def signed_up(self, device="a", email=EMAIL) -> dict:
        """Creates an account and returns the headers of a signed-in computer."""
        assert self.register(email).status_code == 202
        assert self.verify(email=email).status_code == 200
        return self.headers(self.login(device, email))

    @staticmethod
    def headers(response) -> dict:
        assert response.status_code == 200, response.text
        return {"Authorization": f"Bearer {response.json()['access_token']}"}


@pytest.fixture
def api(client, mails):
    return Api(client, mails)


@pytest.fixture
def unknown_id():
    return str(uuid.uuid4())
