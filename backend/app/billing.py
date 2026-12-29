import logging
from datetime import UTC, datetime, timedelta
from typing import Annotated, Any

import stripe
from fastapi import APIRouter, Depends, Header, Request
from sqlalchemy import select
from sqlalchemy.orm import Session

from .config import get_settings
from .deps import CurrentLogin, Db, fail
from .entitlement import paid_subscription
from .models import Subscription, User, now
from .ratelimit import limit
from .schemas import Message, Url

router = APIRouter(prefix="/v1")
log = logging.getLogger("cooldown.billing")

ENDED = ("canceled", "incomplete_expired")


def get_stripe() -> stripe.StripeClient:
    settings = get_settings()
    if settings.stripe_secret_key is None:
        fail(503, "billing_unavailable", "Payments are not available right now.")
    options: dict[str, Any] = {"max_network_retries": 2}
    if settings.stripe_api_base:
        options["base_addresses"] = {"api": settings.stripe_api_base}
    return stripe.StripeClient(settings.stripe_secret_key.get_secret_value(), **options)


Stripe = Annotated[stripe.StripeClient, Depends(get_stripe)]


def stripe_failed(error: stripe.StripeError):
    log.error("Stripe request failed: %s %s", type(error).__name__, error.request_id)
    fail(502, "billing_unavailable", "Stripe did not answer. Try again in a moment.")


def customer_id(db: Session, client: stripe.StripeClient, user: User) -> str:
    # The lock keeps a double click from creating two customers.
    user = db.get_one(User, user.id, with_for_update=True, populate_existing=True)
    if user.stripe_customer_id is None:
        customer = client.v1.customers.create(
            {"email": user.email, "metadata": {"user_id": str(user.id)}},
            {"idempotency_key": f"customer-{user.id}"},
        )
        user.stripe_customer_id = customer.id
    db.commit()
    return user.stripe_customer_id


@router.post("/billing/checkout")
def checkout(current: CurrentLogin, db: Db, client: Stripe) -> Url:
    user = current.user
    settings = get_settings()
    if settings.stripe_price_id is None:
        fail(503, "billing_unavailable", "Payments are not available right now.")
    limit(db, "checkout", str(user.id), 10, 3600)
    if paid_subscription(db, user):
        fail(409, "already_subscribed", "You already have a subscription.")

    subscription_data: dict[str, Any] = {"metadata": {"user_id": str(user.id)}}
    # Paying early must not cost trial days. Stripe needs the end to be over 48 hours away.
    if user.trial_ends_at and user.trial_ends_at > now() + timedelta(hours=49):
        subscription_data["trial_end"] = int(user.trial_ends_at.timestamp())
    params: dict[str, Any] = {
        "mode": "subscription",
        "customer": None,
        "line_items": [{"price": settings.stripe_price_id, "quantity": 1}],
        "subscription_data": subscription_data,
        "success_url": f"{settings.site_url}/checkout/success",
        "cancel_url": f"{settings.site_url}/checkout/canceled",
    }
    if settings.stripe_managed_payments:
        params["managed_payments"] = {"enabled": True}
    try:
        params["customer"] = customer_id(db, client, user)
        session = client.v1.checkout.sessions.create(params)
    except stripe.StripeError as error:
        stripe_failed(error)
    return Url(url=session.url)


@router.post("/billing/portal")
def portal(current: CurrentLogin, db: Db, client: Stripe) -> Url:
    """Where the person changes card, sees invoices and cancels."""
    if current.user.stripe_customer_id is None:
        fail(409, "no_subscription", "You do not have a subscription yet.")
    limit(db, "portal", str(current.user.id), 30, 3600)
    try:
        session = client.v1.billing_portal.sessions.create(
            {"customer": current.user.stripe_customer_id, "return_url": f"{get_settings().site_url}/account"}
        )
    except stripe.StripeError as error:
        stripe_failed(error)
    return Url(url=session.url)


def to_datetime(timestamp: int | None) -> datetime | None:
    return datetime.fromtimestamp(timestamp, UTC) if timestamp else None


def sync_subscription(db: Session, client: stripe.StripeClient, customer: str, subscription_id: str) -> None:
    """Copies the current state from Stripe, because events can arrive late, twice or out of order."""
    user = db.scalar(select(User).where(User.stripe_customer_id == customer).with_for_update())
    if user is None:
        # A deleted account, or a customer that was made by hand in Stripe.
        log.warning("No account for the customer of subscription %s", subscription_id)
        return
    remote = client.v1.subscriptions.retrieve(subscription_id)
    items = remote["items"]["data"]
    # Stripe keeps cancel_at_period_end and cancel_at apart, depending on how it was canceled.
    period_end = max((item["current_period_end"] for item in items), default=None)
    cancels_at = remote.cancel_at or (period_end if remote.cancel_at_period_end else None)
    db.merge(
        Subscription(
            stripe_id=subscription_id,
            user_id=user.id,
            status=remote.status,
            current_period_end=to_datetime(period_end),
            cancels_at=to_datetime(cancels_at),
        )
    )
    db.commit()


async def raw_body(request: Request) -> bytes:
    return await request.body()


@router.post("/stripe/webhook", include_in_schema=False)
def webhook(
    db: Db,
    client: Stripe,
    payload: Annotated[bytes, Depends(raw_body)],
    stripe_signature: Annotated[str | None, Header()] = None,
) -> Message:
    secret = get_settings().stripe_webhook_secret
    if secret is None:
        fail(503, "billing_unavailable", "Payments are not available right now.")
    try:
        event = client.construct_event(payload, stripe_signature, secret.get_secret_value())
    except (ValueError, stripe.SignatureVerificationError):
        fail(400, "invalid_signature", "The signature is wrong.")

    if event.type.startswith("customer.subscription."):
        subscription = event.data.object
        try:
            sync_subscription(db, client, subscription["customer"], subscription["id"])
        except stripe.StripeError as error:
            # Any status but 2xx makes Stripe send the event again.
            stripe_failed(error)
    return Message(message="ok")


def cancel_all(db: Session, user: User) -> None:
    subscriptions = db.scalars(
        select(Subscription).where(Subscription.user_id == user.id, Subscription.status.not_in(ENDED))
    ).all()
    if not subscriptions:
        return
    client = get_stripe()
    for subscription in subscriptions:
        try:
            client.v1.subscriptions.cancel(subscription.stripe_id)
        except stripe.InvalidRequestError as error:
            # Already gone in Stripe, which is what we want.
            if error.code != "resource_missing":
                stripe_failed(error)
        except stripe.StripeError as error:
            stripe_failed(error)
