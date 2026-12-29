import secrets
import uuid
from datetime import timedelta

from fastapi import APIRouter, BackgroundTasks, Response
from sqlalchemy import delete, select
from sqlalchemy.dialects.postgresql import insert
from sqlalchemy.orm import Session

from . import billing
from .config import get_settings
from .deps import CurrentLogin, Db, Ip, fail
from .entitlement import get_entitlement
from .mail import send_mail
from .models import AuditEvent, Device, EmailCode, RefreshToken, User, now
from .ratelimit import limit
from .schemas import (
    Account,
    ChangePasswordRequest,
    DeviceOut,
    EmailRequest,
    Entitlement,
    LoginRequest,
    Message,
    PasswordRequest,
    RefreshRequest,
    RegisterRequest,
    ResetRequest,
    Tokens,
    VerifyRequest,
)
from .security import create_access_token, hash_password, sha256, verify_password

router = APIRouter(prefix="/v1")

HOUR = 3600
DAY = 24 * HOUR
CODE_LIFETIME = timedelta(minutes=15)
CODE_ATTEMPTS = 5
# A computer that lost the reply to a refresh may retry with the same token for this long.
REFRESH_RETRY = timedelta(seconds=60)
CODE_SENT = Message(message="Check your email for a code.")


def record(db: Session, user: User, event: str) -> None:
    db.add(AuditEvent(user_id=user.id, event=event))


def limit_password_attempts(db: Session, ip: str, email: str) -> None:
    limit(db, "password-ip", ip, 100, HOUR)
    limit(db, "password-ip-email", f"{ip}:{email}", 10, 15 * 60)
    limit(db, "password-email", email, 50, HOUR)


def limit_mail(db: Session, ip: str, email: str) -> None:
    limit(db, "mail-ip", ip, 20, HOUR)
    limit(db, "mail", email, 5, HOUR)
    limit(db, "mail", email, 10, DAY)


def find_user(db: Session, email: str, lock: bool = False) -> User | None:
    query = select(User).where(User.email == email)
    return db.scalar(query.with_for_update() if lock else query)


def new_code(db: Session, user: User, purpose: str) -> str:
    code = f"{secrets.randbelow(10**8):08d}"
    values = {
        "code_hash": sha256(f"{user.id}:{code}"),
        "expires_at": now() + CODE_LIFETIME,
        "attempts": 0,
    }
    db.execute(
        insert(EmailCode)
        .values(user_id=user.id, purpose=purpose, **values)
        .on_conflict_do_update(index_elements=["user_id", "purpose"], set_=values)
    )
    return code


def use_code(db: Session, user: User | None, purpose: str, code: str) -> bool:
    if user is None:
        return False
    stored = db.get(EmailCode, (user.id, purpose), with_for_update=True)
    if stored is None or stored.expires_at <= now() or stored.attempts >= CODE_ATTEMPTS:
        return False
    if not secrets.compare_digest(stored.code_hash, sha256(f"{user.id}:{code}")):
        stored.attempts += 1
        db.commit()
        return False
    db.delete(stored)
    return True


def verification_mail(code: str) -> tuple[str, str]:
    return (
        "Your Cooldown code",
        f"Your code is {code}. Enter it in Cooldown within 15 minutes.\n\n"
        "If you did not create an account, ignore this email.",
    )


@router.post("/auth/register", status_code=202)
def register(body: RegisterRequest, db: Db, ip: Ip, tasks: BackgroundTasks) -> Message:
    """Answers the same whether or not the address already has an account."""
    limit_mail(db, ip, body.email)
    password_hash = hash_password(body.password)
    db.execute(
        insert(User)
        .values(id=uuid.uuid4(), email=body.email, password_hash=password_hash, created_at=now())
        .on_conflict_do_nothing(index_elements=["email"])
    )
    user = find_user(db, body.email, lock=True)
    if user is None or user.verified_at:
        db.rollback()
        tasks.add_task(
            send_mail,
            body.email,
            "You already have a Cooldown account",
            "Someone tried to create an account with this address, but you already have one.\n\n"
            "Sign in as usual, or choose Forgot password in Cooldown.",
        )
        return CODE_SENT
    user.password_hash = password_hash
    code = new_code(db, user, "verify")
    db.commit()
    tasks.add_task(send_mail, user.email, *verification_mail(code))
    return CODE_SENT


@router.post("/auth/resend-code", status_code=202)
def resend_code(body: EmailRequest, db: Db, ip: Ip, tasks: BackgroundTasks) -> Message:
    limit_mail(db, ip, body.email)
    user = find_user(db, body.email)
    if user and not user.verified_at:
        code = new_code(db, user, "verify")
        db.commit()
        tasks.add_task(send_mail, user.email, *verification_mail(code))
    return CODE_SENT


@router.post("/auth/verify")
def verify(body: VerifyRequest, db: Db, ip: Ip) -> Message:
    limit_password_attempts(db, ip, body.email)
    user = find_user(db, body.email, lock=True)
    if not verify_password(body.password, user.password_hash if user else None) or not use_code(
        db, user, "verify", body.code
    ):
        fail(400, "invalid_code", "The code is wrong or has expired.")
    if not user.verified_at:
        user.verified_at = now()
        user.trial_ends_at = now() + timedelta(days=get_settings().trial_days)
        record(db, user, "verified")
    db.commit()
    return Message(message="Your account is ready.")


@router.post("/auth/login")
def login(body: LoginRequest, db: Db, ip: Ip) -> Tokens:
    limit_password_attempts(db, ip, body.email)
    # The lock keeps two sign-ins at once from exceeding the device limit.
    user = find_user(db, body.email, lock=True)
    if not verify_password(body.password, user.password_hash if user else None):
        fail(401, "invalid_login", "The email or password is wrong.")
    if not user.verified_at:
        fail(403, "email_not_verified", "Confirm your email address first.")

    if body.replace_device:
        db.execute(delete(Device).where(Device.user_id == user.id, Device.id == body.replace_device))
    device_hash = sha256(body.device_id)
    device = db.scalar(select(Device).where(Device.user_id == user.id, Device.device_hash == device_hash))
    if device is None:
        devices = db.scalars(
            select(Device).where(Device.user_id == user.id).order_by(Device.last_seen_at)
        ).all()
        max_devices = get_settings().max_devices
        if len(devices) >= max_devices:
            fail(
                409,
                "device_limit",
                f"You can use Cooldown on {max_devices} computers. Sign one of them out first.",
                devices=[DeviceOut.model_validate(d).model_dump(mode="json") for d in devices],
            )
        device = Device(user_id=user.id, device_hash=device_hash, name=body.device_name)
        db.add(device)
    device.name = body.device_name
    device.last_seen_at = now()
    db.flush()
    db.execute(delete(RefreshToken).where(RefreshToken.device_id == device.id))
    record(db, user, "login")
    return issue_tokens(db, device)


def issue_tokens(db: Session, device: Device) -> Tokens:
    settings = get_settings()
    refresh_token = secrets.token_urlsafe(48)
    db.add(
        RefreshToken(
            token_hash=sha256(refresh_token),
            device_id=device.id,
            expires_at=now() + timedelta(days=settings.refresh_token_days),
        )
    )
    db.commit()
    return Tokens(
        access_token=create_access_token(device.user_id, device.id),
        refresh_token=refresh_token,
        expires_in=settings.access_token_minutes * 60,
    )


@router.post("/auth/refresh")
def refresh(body: RefreshRequest, db: Db) -> Tokens:
    token = db.get(RefreshToken, sha256(body.refresh_token), with_for_update=True)
    if token is None or token.expires_at <= now():
        fail(401, "invalid_token", "Sign in again.")
    device = db.get_one(Device, token.device_id)
    if token.used_at is None:
        token.used_at = now()
        # Kept for a while, to notice if a copied token is used later.
        token.expires_at = min(token.expires_at, now() + timedelta(days=7))
    elif now() - token.used_at > REFRESH_RETRY:
        # Two parties hold the same token, so neither can be trusted.
        db.delete(device)
        db.commit()
        fail(401, "invalid_token", "Sign in again.")
    device.last_seen_at = now()
    return issue_tokens(db, device)


@router.post("/auth/logout", status_code=204)
def logout(current: CurrentLogin, db: Db) -> Response:
    db.delete(current.device)
    db.commit()
    return Response(status_code=204)


@router.post("/auth/forgot-password", status_code=202)
def forgot_password(body: EmailRequest, db: Db, ip: Ip, tasks: BackgroundTasks) -> Message:
    limit_mail(db, ip, body.email)
    user = find_user(db, body.email)
    if user and user.verified_at:
        code = new_code(db, user, "reset")
        db.commit()
        tasks.add_task(
            send_mail,
            user.email,
            "Reset your Cooldown password",
            f"Your code is {code}. Enter it in Cooldown within 15 minutes to choose a new password.\n\n"
            "If you did not ask for this, ignore this email. Your password stays the same.",
        )
    return CODE_SENT


@router.post("/auth/reset-password")
def reset_password(body: ResetRequest, db: Db, ip: Ip) -> Message:
    limit_password_attempts(db, ip, body.email)
    user = find_user(db, body.email, lock=True)
    if not use_code(db, user, "reset", body.code):
        fail(400, "invalid_code", "The code is wrong or has expired.")
    user.password_hash = hash_password(body.new_password)
    db.execute(delete(Device).where(Device.user_id == user.id))
    record(db, user, "password_reset")
    db.commit()
    return Message(message="Your password is changed. Sign in again on your computers.")


def check_password(db: Session, ip: str, user: User, password: str) -> None:
    limit_password_attempts(db, ip, user.email)
    if not verify_password(password, user.password_hash):
        fail(403, "wrong_password", "The password is wrong.")


@router.post("/me/password")
def change_password(body: ChangePasswordRequest, current: CurrentLogin, db: Db, ip: Ip) -> Message:
    user, device = current
    check_password(db, ip, user, body.password)
    user.password_hash = hash_password(body.new_password)
    db.execute(delete(Device).where(Device.user_id == user.id, Device.id != device.id))
    record(db, user, "password_changed")
    db.commit()
    return Message(message="Your password is changed. Your other computers are signed out.")


@router.get("/me")
def me(current: CurrentLogin, db: Db) -> Account:
    user, device = current
    devices = db.scalars(select(Device).where(Device.user_id == user.id).order_by(Device.created_at))
    return Account(
        email=user.email,
        created_at=user.created_at,
        current_device=device.id,
        devices=[DeviceOut.model_validate(d) for d in devices],
        entitlement=get_entitlement(db, user, device),
    )


@router.get("/entitlement")
def entitlement(current: CurrentLogin, db: Db) -> Entitlement:
    return get_entitlement(db, *current)


@router.delete("/devices/{device_id}", status_code=204)
def remove_device(device_id: uuid.UUID, current: CurrentLogin, db: Db) -> Response:
    device = db.get(Device, device_id)
    if device is None or device.user_id != current.user.id:
        fail(404, "not_found", "That computer is not on your account.")
    db.delete(device)
    record(db, current.user, "device_removed")
    db.commit()
    return Response(status_code=204)


@router.get("/me/export")
def export(current: CurrentLogin, db: Db) -> dict:
    """Everything stored about the person, for GDPR access requests."""
    user = current.user

    def rows(model, *hidden: str) -> list[dict]:
        columns = [c.key for c in model.__table__.columns if c.key not in ("user_id", *hidden)]
        return [
            {name: getattr(row, name) for name in columns}
            for row in db.scalars(select(model).where(model.user_id == user.id))
        ]

    return {
        "email": user.email,
        "created_at": user.created_at,
        "verified_at": user.verified_at,
        "trial_ends_at": user.trial_ends_at,
        "stripe_customer_id": user.stripe_customer_id,
        "devices": rows(Device),
        "subscriptions": rows(billing.Subscription),
        "events": rows(AuditEvent, "id"),
    }


@router.post("/me/delete", status_code=204)
def delete_account(body: PasswordRequest, current: CurrentLogin, db: Db, ip: Ip) -> Response:
    check_password(db, ip, current.user, body.password)
    # First, so that nobody keeps paying for an account that is gone.
    billing.cancel_all(db, current.user)
    db.delete(current.user)
    db.commit()
    return Response(status_code=204)
