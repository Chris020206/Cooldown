"""Deletes data that is past its retention time. Run daily: python -m app.cleanup"""

from datetime import timedelta

from sqlalchemy import delete
from sqlalchemy.orm import Session

from .db import get_engine
from .models import AuditEvent, EmailCode, RateLimit, RefreshToken, User, now


def cleanup(db: Session) -> None:
    db.execute(delete(RateLimit).where(RateLimit.expires_at < now()))
    db.execute(delete(EmailCode).where(EmailCode.expires_at < now()))
    db.execute(delete(RefreshToken).where(RefreshToken.expires_at < now()))
    db.execute(delete(AuditEvent).where(AuditEvent.created_at < now() - timedelta(days=365)))
    # Addresses that were never confirmed may belong to someone else.
    db.execute(delete(User).where(User.verified_at.is_(None), User.created_at < now() - timedelta(days=7)))
    db.commit()


if __name__ == "__main__":
    with Session(get_engine()) as session:
        cleanup(session)
