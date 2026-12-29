import time
from datetime import UTC, datetime

from fastapi import HTTPException
from sqlalchemy.dialects.postgresql import insert
from sqlalchemy.orm import Session

from .models import RateLimit
from .security import sha256


def limit(db: Session, name: str, subject: str, count: int, seconds: int) -> None:
    """Counts one attempt, and refuses it when the window already holds `count`."""
    current = int(time.time())
    window = current // seconds
    statement = (
        insert(RateLimit)
        .values(
            key_hash=sha256(f"{name}:{seconds}:{subject}"),
            window=window,
            count=1,
            expires_at=datetime.fromtimestamp((window + 1) * seconds, UTC),
        )
        .on_conflict_do_update(index_elements=["key_hash", "window"], set_={"count": RateLimit.count + 1})
        .returning(RateLimit.count)
    )
    attempts = db.execute(statement).scalar_one()
    # Commit now, so that a refused request still counts.
    db.commit()
    if attempts > count:
        raise HTTPException(
            429,
            {"code": "too_many_attempts", "message": "Too many attempts. Wait a while and try again."},
            headers={"Retry-After": str((window + 1) * seconds - current)},
        )
