import uuid
from datetime import datetime
from typing import Annotated

from pydantic import AfterValidator, BaseModel, ConfigDict, EmailStr, Field, StringConstraints

Email = Annotated[EmailStr, AfterValidator(str.lower)]
# The upper limit keeps password hashing cheap.
Password = Annotated[str, Field(min_length=10, max_length=128)]
Code = Annotated[str, StringConstraints(strip_whitespace=True, pattern=r"^[0-9]{8}$")]


class EmailRequest(BaseModel):
    email: Email


class RegisterRequest(EmailRequest):
    password: Password


class VerifyRequest(EmailRequest):
    # Required, so that a code only confirms an account made by the same person.
    password: str = Field(max_length=128)
    code: Code


class ResetRequest(EmailRequest):
    code: Code
    new_password: Password


class ChangePasswordRequest(BaseModel):
    password: str = Field(max_length=128)
    new_password: Password


class PasswordRequest(BaseModel):
    password: str = Field(max_length=128)


class LoginRequest(EmailRequest):
    password: str = Field(max_length=128)
    device_id: str = Field(min_length=16, max_length=128)
    device_name: Annotated[str, StringConstraints(strip_whitespace=True, min_length=1, max_length=64)]
    # Signs this device out first, when the account already has the most devices allowed.
    replace_device: uuid.UUID | None = None


class RefreshRequest(BaseModel):
    refresh_token: str = Field(max_length=128)


class Message(BaseModel):
    message: str


class Tokens(BaseModel):
    access_token: str
    refresh_token: str
    expires_in: int


class DeviceOut(BaseModel):
    model_config = ConfigDict(from_attributes=True)

    id: uuid.UUID
    name: str
    created_at: datetime
    last_seen_at: datetime


class Entitlement(BaseModel):
    entitled: bool
    status: str
    access_ends_at: datetime | None
    renews_at: datetime | None
    token: str | None


class Account(BaseModel):
    email: str
    created_at: datetime
    current_device: uuid.UUID
    devices: list[DeviceOut]
    entitlement: Entitlement


class Url(BaseModel):
    url: str
