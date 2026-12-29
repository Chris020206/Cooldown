from functools import lru_cache

from pydantic import SecretStr, field_validator, model_validator
from pydantic_settings import BaseSettings, SettingsConfigDict


class Settings(BaseSettings):
    model_config = SettingsConfigDict(env_file=".env", extra="ignore")

    environment: str = "development"
    database_url: str
    # EC P-256 private key in PEM format. Signs access tokens and offline entitlements.
    signing_key: SecretStr
    site_url: str = "http://localhost:3000"

    trial_days: int = 14
    max_devices: int = 3
    offline_grace_hours: int = 72
    access_token_minutes: int = 15
    refresh_token_days: int = 60

    stripe_secret_key: SecretStr | None = None
    stripe_webhook_secret: SecretStr | None = None
    stripe_price_id: str | None = None
    # Stripe as merchant of record: it handles VAT, receipts and disputes for an extra fee.
    stripe_managed_payments: bool = False
    # Only for tests, to reach stripe-mock.
    stripe_api_base: str | None = None

    mailgun_api_key: SecretStr | None = None
    mailgun_domain: str | None = None
    mailgun_api_base: str = "https://api.eu.mailgun.net"
    mail_from: str = "Cooldown <no-reply@localhost>"

    @field_validator("database_url")
    @classmethod
    def use_psycopg(cls, value: str) -> str:
        # Hosts hand out postgres:// or postgresql://, but SQLAlchemy needs the driver name.
        for prefix in ("postgres://", "postgresql://"):
            if value.startswith(prefix):
                return "postgresql+psycopg://" + value.removeprefix(prefix)
        return value

    @field_validator("signing_key", mode="before")
    @classmethod
    def restore_newlines(cls, value):
        # Many hosts only accept environment variables on one line.
        return value.replace("\\n", "\n") if isinstance(value, str) else value

    @model_validator(mode="after")
    def require_production_settings(self):
        if self.environment == "production":
            required = (
                "stripe_secret_key",
                "stripe_webhook_secret",
                "stripe_price_id",
                "mailgun_api_key",
                "mailgun_domain",
            )
            missing = [name.upper() for name in required if not getattr(self, name)]
            if missing:
                raise ValueError(f"Missing settings for production: {', '.join(missing)}")
            if not self.site_url.startswith("https://"):
                raise ValueError("SITE_URL must use https in production")
        return self


@lru_cache
def get_settings() -> Settings:
    return Settings()
