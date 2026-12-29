from fastapi import FastAPI, Request
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse, PlainTextResponse
from sqlalchemy import text

from . import accounts, billing
from .config import get_settings
from .deps import Db
from .security import public_key_pem

settings = get_settings()
# Stops a deploy with a broken key at startup, before it takes traffic.
public_key_pem()

app = FastAPI(
    title="Cooldown API",
    docs_url=None if settings.environment == "production" else "/docs",
    redoc_url=None,
    openapi_url=None if settings.environment == "production" else "/openapi.json",
)
app.include_router(accounts.router)
app.include_router(billing.router)


@app.exception_handler(RequestValidationError)
def invalid_request(request: Request, error: RequestValidationError) -> JSONResponse:
    # The default answer repeats what was sent, passwords included.
    fields = sorted({str(e["loc"][-1]) for e in error.errors()})
    detail = {
        "code": "invalid_request",
        "message": f"Check these fields: {', '.join(fields)}.",
        "fields": fields,
    }
    return JSONResponse({"detail": detail}, 422)


@app.get("/health")
def health(db: Db) -> dict:
    db.execute(text("select 1"))
    return {"status": "ok"}


@app.get("/v1/public-key", response_class=PlainTextResponse)
def public_key() -> str:
    """The key that the app uses to check entitlements."""
    return public_key_pem()
