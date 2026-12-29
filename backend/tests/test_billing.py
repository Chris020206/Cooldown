import hashlib
import hmac
import json
import time
from datetime import timedelta
from types import SimpleNamespace

import jwt
import pytest
import stripe
from conftest import EMAIL, PASSWORD
from sqlalchemy import func, select, update

from app import billing
from app.config import Settings, get_settings
from app.main import app
from app.models import Subscription, User, now

DAY = 24 * 3600


class FakeStripe:
    """Real event checks, but subscriptions come from `remote`, as if they were in Stripe."""

    def __init__(self):
        self.remote: dict[str, dict] = {}
        self.canceled: list[str] = []
        self.error: stripe.StripeError | None = None
        self.v1 = SimpleNamespace(subscriptions=self)
        self.construct_event = billing.get_stripe().construct_event

    def retrieve(self, subscription_id):
        if self.error:
            raise self.error
        return stripe.Subscription.construct_from(self.remote[subscription_id], "sk_test_123")

    def cancel(self, subscription_id):
        if self.error:
            raise self.error
        self.canceled.append(subscription_id)

    def set(self, status, subscription_id="sub_1", **extra):
        self.remote[subscription_id] = {
            "id": subscription_id,
            "object": "subscription",
            "status": status,
            "cancel_at": None,
            "cancel_at_period_end": False,
            "items": {"object": "list", "data": [{"current_period_end": int(time.time()) + 30 * DAY}]},
        } | extra


@pytest.fixture
def fake(monkeypatch):
    fake = FakeStripe()
    app.dependency_overrides[billing.get_stripe] = lambda: fake
    monkeypatch.setattr(billing, "get_stripe", lambda: fake)
    yield fake
    app.dependency_overrides.clear()


@pytest.fixture
def subscriber(api, db, fake):
    """An account whose trial is over and that has a Stripe customer."""
    headers = api.signed_up()
    db.execute(update(User).values(stripe_customer_id="cus_1", trial_ends_at=now()))
    db.commit()
    return headers


def send_event(client, event="updated", subscription_id="sub_1", customer="cus_1", secret="whsec_test"):
    payload = json.dumps(
        {
            "id": "evt_1",
            "object": "event",
            "type": f"customer.subscription.{event}",
            "data": {"object": {"id": subscription_id, "object": "subscription", "customer": customer}},
        }
    )
    timestamp = int(time.time())
    signature = hmac.new(secret.encode(), f"{timestamp}.{payload}".encode(), hashlib.sha256).hexdigest()
    headers = {"Stripe-Signature": f"t={timestamp},v1={signature}"}
    return client.post("/v1/stripe/webhook", content=payload, headers=headers)


def entitlement(client, headers):
    return client.get("/v1/entitlement", headers=headers).json()


def test_checkout_and_portal_are_accepted_by_stripe(api, client, db, monkeypatch):
    """stripe-mock refuses parameters that are not in Stripe's API."""
    monkeypatch.setattr(get_settings(), "stripe_managed_payments", True)
    headers = api.signed_up()
    assert client.post("/v1/billing/portal", headers=headers).status_code == 409
    response = client.post("/v1/billing/checkout", headers=headers)
    assert response.status_code == 200, response.text
    assert response.json()["url"].startswith("https://")
    customer = db.scalar(select(User.stripe_customer_id))
    assert customer.startswith("cus_")

    response = client.post("/v1/billing/portal", headers=headers)
    assert response.status_code == 200, response.text
    assert response.json()["url"].startswith("https://")


@pytest.mark.parametrize(("hours_left", "keeps_trial"), [(100, True), (48, False), (-1, False)])
def test_paying_early_keeps_the_trial_days(api, client, db, monkeypatch, hours_left, keeps_trial):
    sent = {}

    def create(params, *_):
        sent.update(params)
        return SimpleNamespace(id="cus_1", url="https://checkout.test")

    v1 = SimpleNamespace(
        customers=SimpleNamespace(create=create),
        checkout=SimpleNamespace(sessions=SimpleNamespace(create=create)),
    )
    monkeypatch.setitem(app.dependency_overrides, billing.get_stripe, lambda: SimpleNamespace(v1=v1))
    headers = api.signed_up()
    db.execute(update(User).values(trial_ends_at=now() + timedelta(hours=hours_left)))
    db.commit()
    assert client.post("/v1/billing/checkout", headers=headers).status_code == 200
    assert ("trial_end" in sent["subscription_data"]) == keeps_trial


@pytest.mark.parametrize(
    ("status", "entitled"),
    [
        ("active", True),
        ("trialing", True),
        ("past_due", True),
        ("incomplete", False),
        ("unpaid", False),
        ("paused", False),
        ("canceled", False),
    ],
)
def test_subscription_status_decides_access(client, fake, subscriber, status, entitled):
    assert entitlement(client, subscriber)["entitled"] is False
    fake.set(status)
    assert send_event(client).status_code == 200
    body = entitlement(client, subscriber)
    assert body["entitled"] is entitled
    assert (body["token"] is not None) is entitled


def test_old_event_does_not_bring_back_a_canceled_subscription(client, fake, subscriber):
    fake.set("canceled")
    send_event(client, "deleted")
    send_event(client, "created")
    assert entitlement(client, subscriber)["entitled"] is False


def test_repeated_event_keeps_one_subscription(client, db, fake, subscriber):
    fake.set("active")
    assert [send_event(client).status_code for _ in range(3)] == [200] * 3
    assert db.scalar(select(func.count()).select_from(Subscription)) == 1


@pytest.mark.parametrize("way", ["cancel_at", "cancel_at_period_end"])
def test_canceled_subscription_works_until_it_ends(client, fake, subscriber, way):
    end = int(time.time()) + DAY
    fake.set(
        "active",
        **{way: end if way == "cancel_at" else True},
        items={"object": "list", "data": [{"current_period_end": end}]},
    )
    send_event(client)
    body = entitlement(client, subscriber)
    assert body["entitled"] is True
    assert body["renews_at"] is None
    assert jwt.decode(body["token"], options={"verify_signature": False})["exp"] <= end


def test_second_subscription_is_refused(client, fake, subscriber):
    fake.set("active")
    send_event(client)
    response = client.post("/v1/billing/checkout", headers=subscriber)
    assert response.json()["detail"]["code"] == "already_subscribed"


def test_forged_event_is_refused(client, db, fake, subscriber):
    fake.set("active")
    assert send_event(client, secret="whsec_wrong").status_code == 400
    assert client.post("/v1/stripe/webhook", content="{}").status_code == 400
    assert db.scalar(select(func.count()).select_from(Subscription)) == 0


def test_event_is_retried_when_stripe_does_not_answer(client, fake, subscriber):
    fake.error = stripe.APIConnectionError("down")
    assert send_event(client).status_code == 502
    fake.error = None
    fake.set("active")
    assert send_event(client).status_code == 200
    assert entitlement(client, subscriber)["entitled"] is True


def test_event_for_an_unknown_customer_is_accepted(client, fake):
    assert send_event(client, customer="cus_other").status_code == 200


def test_deleting_the_account_cancels_the_subscription_first(client, db, fake, subscriber):
    fake.set("active")
    send_event(client)
    body = {"password": PASSWORD}
    fake.error = stripe.APIConnectionError("down")
    assert client.post("/v1/me/delete", json=body, headers=subscriber).status_code == 502
    assert db.scalar(select(User.email)) == EMAIL, "the account stays while the subscription does"
    fake.error = None
    assert client.post("/v1/me/delete", json=body, headers=subscriber).status_code == 204
    assert fake.canceled == ["sub_1"]
    assert db.scalar(select(func.count()).select_from(User)) == 0


def test_production_refuses_to_start_without_secrets():
    values = {"environment": "production", "database_url": "postgresql://x", "signing_key": "x"}
    with pytest.raises(ValueError, match="MAILGUN_API_KEY"):
        Settings(**values, mailgun_api_key=None, _env_file=None)
