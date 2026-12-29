import re
from concurrent.futures import ThreadPoolExecutor
from datetime import timedelta

import jwt
import pytest
from conftest import EMAIL, PASSWORD
from sqlalchemy import func, select, update

from app.cleanup import cleanup
from app.models import AuditEvent, Device, EmailCode, RateLimit, RefreshToken, User, now


def code_of(response) -> str:
    return response.json()["detail"]["code"]


def test_new_account_gets_a_trial_that_works_offline(api, client):
    headers = api.signed_up()
    body = client.get("/v1/me", headers=headers).json()
    assert body["email"] == EMAIL
    assert [d["name"] for d in body["devices"]] == ["PC a"]
    assert body["entitlement"]["status"] == "trial"

    # The desktop app only has the public key.
    key = client.get("/v1/public-key").text
    claims = jwt.decode(body["entitlement"]["token"], key, algorithms=["ES256"], audience="cooldown-app")
    assert claims["exp"] - claims["iat"] == 72 * 3600
    assert "email" not in claims


def test_offline_token_does_not_outlive_the_trial(api, client, db):
    headers = api.signed_up()
    ends = now() + timedelta(hours=5)
    db.execute(update(User).values(trial_ends_at=ends))
    db.commit()
    token = client.get("/v1/entitlement", headers=headers).json()["token"]
    claims = jwt.decode(token, options={"verify_signature": False})
    assert abs(claims["exp"] - ends.timestamp()) <= 1

    db.execute(update(User).values(trial_ends_at=now()))
    db.commit()
    body = client.get("/v1/entitlement", headers=headers).json()
    assert (body["entitled"], body["token"]) == (False, None)


def test_offline_token_is_not_an_access_token(api, client):
    headers = api.signed_up()
    token = client.get("/v1/entitlement", headers=headers).json()["token"]
    assert client.get("/v1/me", headers={"Authorization": f"Bearer {token}"}).status_code == 401


def test_register_does_not_reveal_accounts(api, mails):
    api.signed_up()
    known, unknown = api.register(), api.register("other@example.com")
    assert (known.status_code, known.json()) == (unknown.status_code, unknown.json())
    assert "already have" in mails[-2][1]
    # The password of the existing account is untouched.
    api.register(password="something else 123")
    assert api.login().status_code == 200


def test_email_is_not_case_sensitive(api):
    api.signed_up()
    assert api.login(email="Player@Example.com").status_code == 200


def test_login_needs_a_confirmed_email(api):
    api.register()
    assert code_of(api.login()) == "email_not_verified"


def test_code_cannot_confirm_a_password_set_by_someone_else(api):
    api.register()
    api.register(password="attacker password")
    assert api.verify().status_code == 400


def test_code_stops_working_after_five_wrong_tries(api):
    api.register()
    code = api.code()
    wrong = f"{(int(code) + 1) % 10**8:08d}"
    assert [api.verify(wrong).status_code for _ in range(5)] == [400] * 5
    assert api.verify(code).status_code == 400


def test_code_works_once_and_expires(api, db):
    api.register()
    db.execute(update(EmailCode).values(expires_at=now()))
    db.commit()
    assert api.verify().status_code == 400
    api.client.post("/v1/auth/resend-code", json={"email": EMAIL})
    assert api.verify().status_code == 200
    assert api.verify().status_code == 400


def test_wrong_password_and_unknown_account_look_the_same(api):
    api.signed_up()
    wrong, unknown = api.login(password="wrong password"), api.login(email="nobody@example.com")
    assert (wrong.status_code, wrong.json()) == (unknown.status_code, unknown.json()) == (401, wrong.json())


def test_password_guessing_is_limited(api):
    api.signed_up()
    answers = [api.login(password="wrong password").status_code for _ in range(12)]
    assert answers[-1] == 429
    response = api.login()
    assert response.status_code == 429
    assert int(response.headers["Retry-After"]) > 0


def test_mail_is_limited(api, mails):
    answers = [api.register().status_code for _ in range(6)]
    assert answers == [202] * 5 + [429]
    assert len(mails) == 5


def test_fourth_computer_must_replace_another(api, client):
    first = api.signed_up("a")
    api.login("b")
    api.login("c")
    assert api.login("a").status_code == 200, "a known computer can sign in again"

    refused = api.login("d")
    assert (refused.status_code, code_of(refused)) == (409, "device_limit")
    devices = refused.json()["detail"]["devices"]
    replaced = next(d["id"] for d in devices if d["name"] == "PC a")

    headers = api.headers(api.login("d", replace_device=replaced))
    names = [d["name"] for d in client.get("/v1/me", headers=headers).json()["devices"]]
    assert names == ["PC b", "PC c", "PC d"]
    assert client.get("/v1/me", headers=first).status_code == 401


def test_simultaneous_logins_respect_the_device_limit(api, db):
    api.signed_up("a")
    with ThreadPoolExecutor(6) as pool:
        answers = [r.status_code for r in pool.map(api.login, "bcdefg")]
    assert sorted(answers) == [200, 200, 409, 409, 409, 409]
    assert db.scalar(select(func.count()).select_from(Device)) == 3


def test_removing_a_computer_signs_it_out(api, client, unknown_id):
    first = api.signed_up("a")
    second = api.headers(api.login("b"))
    device = client.get("/v1/me", headers=second).json()["current_device"]

    stranger = api.signed_up("c", "stranger@example.com")
    assert client.delete(f"/v1/devices/{device}", headers=stranger).status_code == 404
    assert client.delete(f"/v1/devices/{unknown_id}", headers=first).status_code == 404

    assert client.delete(f"/v1/devices/{device}", headers=first).status_code == 204
    assert client.get("/v1/me", headers=second).status_code == 401


def test_refresh_token_rotates_and_reuse_signs_out(api, client, db):
    api.signed_up()
    old = api.login().json()["refresh_token"]

    def refresh(token):
        return client.post("/v1/auth/refresh", json={"refresh_token": token})

    new = refresh(old)
    assert new.status_code == 200
    assert refresh(old).status_code == 200, "a lost reply can be retried right away"

    db.execute(
        update(RefreshToken)
        .where(RefreshToken.used_at.is_not(None))
        .values(used_at=now() - timedelta(minutes=5))
    )
    db.commit()
    assert refresh(old).status_code == 401
    assert refresh(new.json()["refresh_token"]).status_code == 401
    assert client.get("/v1/me", headers=api.headers(new)).status_code == 401


def test_expired_refresh_token_is_refused(api, client, db):
    api.signed_up()
    token = api.login().json()["refresh_token"]
    db.execute(update(RefreshToken).values(expires_at=now()))
    db.commit()
    assert client.post("/v1/auth/refresh", json={"refresh_token": token}).status_code == 401


def test_logout(api, client):
    headers = api.signed_up()
    assert client.post("/v1/auth/logout", headers=headers).status_code == 204
    assert client.get("/v1/me", headers=headers).status_code == 401


def test_reset_password_signs_out_everywhere(api, client):
    headers = api.signed_up()
    client.post("/v1/auth/forgot-password", json={"email": EMAIL})
    body = {"email": EMAIL, "code": api.code(), "new_password": "a brand new password"}
    assert client.post("/v1/auth/reset-password", json=body).status_code == 200
    assert client.get("/v1/me", headers=headers).status_code == 401
    assert api.login().status_code == 401
    assert api.login(password="a brand new password").status_code == 200
    assert client.post("/v1/auth/reset-password", json=body).status_code == 400


def test_forgot_password_does_not_reveal_accounts(api, client, mails):
    response = client.post("/v1/auth/forgot-password", json={"email": "nobody@example.com"})
    assert response.status_code == 202
    assert mails == []


def test_change_password_keeps_only_this_computer(api, client):
    first = api.signed_up("a")
    second = api.headers(api.login("b"))
    body = {"password": "wrong password", "new_password": "a brand new password"}
    assert client.post("/v1/me/password", json=body, headers=first).status_code == 403
    body["password"] = PASSWORD
    assert client.post("/v1/me/password", json=body, headers=first).status_code == 200
    assert client.get("/v1/me", headers=first).status_code == 200
    assert client.get("/v1/me", headers=second).status_code == 401


@pytest.mark.parametrize("password", ["short", "x" * 129])
def test_password_length(api, password):
    response = api.register(password=password)
    assert response.status_code == 422
    assert response.json()["detail"]["fields"] == ["password"]
    assert password not in response.text


def test_export_holds_the_account_but_no_secrets(api, client):
    headers = api.signed_up()
    response = client.get("/v1/me/export", headers=headers)
    assert response.json()["email"] == EMAIL
    assert [e["event"] for e in response.json()["events"]] == ["verified", "login"]
    assert not re.search("password|token|argon2", response.text)


def test_delete_account_removes_everything(api, client, db):
    headers = api.signed_up()
    assert client.post("/v1/me/delete", json={"password": "wrong"}, headers=headers).status_code == 403
    assert client.post("/v1/me/delete", json={"password": PASSWORD}, headers=headers).status_code == 204
    for model in (User, Device, RefreshToken, EmailCode, AuditEvent):
        assert db.scalar(select(func.count()).select_from(model)) == 0
    assert api.login().status_code == 401


def test_cleanup_keeps_active_accounts(api, db):
    api.signed_up()
    api.register("never-confirmed@example.com")
    old = now() - timedelta(days=400)
    db.execute(update(User).values(created_at=old))
    db.execute(update(AuditEvent).where(AuditEvent.event == "verified").values(created_at=old))
    db.execute(update(RateLimit).values(expires_at=old))
    db.commit()
    cleanup(db)
    assert db.scalars(select(User.email)).all() == [EMAIL]
    assert db.scalars(select(AuditEvent.event)).all() == ["login"]
    assert db.scalar(select(func.count()).select_from(RateLimit)) == 0


def test_health(client):
    assert client.get("/health").json() == {"status": "ok"}
