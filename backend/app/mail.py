import logging

import httpx

from .config import get_settings

log = logging.getLogger("cooldown.mail")


def send_mail(to: str, subject: str, text: str) -> None:
    settings = get_settings()
    if settings.mailgun_api_key is None:
        # Production cannot start without a mail key, so codes only reach the log in development.
        log.warning("Mail is not configured. To: %s\n%s\n%s", to, subject, text)
        return
    try:
        httpx.post(
            f"{settings.mailgun_api_base}/v3/{settings.mailgun_domain}/messages",
            auth=("api", settings.mailgun_api_key.get_secret_value()),
            data={"from": settings.mail_from, "to": to, "subject": subject, "text": text},
            timeout=10,
        ).raise_for_status()
    except httpx.HTTPError as error:
        # The person can ask for a new code. The address stays out of the log.
        log.error("Could not send mail: %s", type(error).__name__)
