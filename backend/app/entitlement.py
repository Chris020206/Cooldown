from datetime import datetime, timedelta

from sqlalchemy import select
from sqlalchemy.orm import Session

from .config import get_settings
from .models import Device, Subscription, User, now
from .schemas import Entitlement
from .security import sign

# Stripe keeps retrying a failed payment while the status is past_due.
PAID_STATUSES = ("active", "trialing", "past_due")


def paid_subscription(db: Session, user: User) -> Subscription | None:
    return db.scalar(
        select(Subscription)
        .where(Subscription.user_id == user.id, Subscription.status.in_(PAID_STATUSES))
        .order_by(Subscription.current_period_end.desc().nulls_last())
        .limit(1)
    )


def get_entitlement(db: Session, user: User, device: Device) -> Entitlement:
    subscription = paid_subscription(db, user)
    access_ends: datetime | None = None
    if subscription:
        status = subscription.status
        access_ends = subscription.cancels_at
    elif user.trial_ends_at and user.trial_ends_at > now():
        status = "trial"
        access_ends = user.trial_ends_at
    else:
        status = "none"

    lifetime = timedelta(hours=get_settings().offline_grace_hours)
    if access_ends:
        # An offline computer must not outlive a trial or a canceled subscription.
        lifetime = max(min(lifetime, access_ends - now()), timedelta(0))
    entitled = status != "none" and lifetime > timedelta(0)
    return Entitlement(
        entitled=entitled,
        status=status,
        access_ends_at=access_ends,
        renews_at=subscription.current_period_end if subscription and not access_ends else None,
        # Works offline until it expires. The app checks the signature and the device.
        token=sign("cooldown-app", lifetime, sub=str(user.id), device=device.device_hash, status=status)
        if entitled
        else None,
    )
