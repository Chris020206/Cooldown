from typing import Annotated, NamedTuple, NoReturn

import jwt
from fastapi import Depends, HTTPException, Request
from fastapi.security import HTTPAuthorizationCredentials, HTTPBearer
from sqlalchemy.orm import Session

from .db import get_session
from .models import Device, User
from .security import read_access_token

Db = Annotated[Session, Depends(get_session)]
_bearer = HTTPBearer(auto_error=False)


def fail(status: int, code: str, message: str, **extra) -> NoReturn:
    raise HTTPException(status, {"code": code, "message": message, **extra})


def client_ip(request: Request) -> str:
    return request.client.host if request.client else "unknown"


Ip = Annotated[str, Depends(client_ip)]


class Login(NamedTuple):
    user: User
    device: Device


def current_login(
    db: Db, credentials: Annotated[HTTPAuthorizationCredentials | None, Depends(_bearer)]
) -> Login:
    if credentials:
        try:
            user_id, device_id = read_access_token(credentials.credentials)
        except (jwt.InvalidTokenError, ValueError):
            fail(401, "invalid_token", "Sign in again.")
        # Looked up every time, so removing a device signs it out at once.
        device = db.get(Device, device_id)
        if device and device.user_id == user_id:
            return Login(db.get_one(User, user_id), device)
    fail(401, "invalid_token", "Sign in again.")


CurrentLogin = Annotated[Login, Depends(current_login)]
