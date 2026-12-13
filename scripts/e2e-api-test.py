#!/usr/bin/env python3
"""Exercise the full HTTP API against a running ShoppingListServer stack.

Used by the high-level Docker Compose and k3s suites. It intentionally uses only
the Python standard library so it runs on a plain test host.
"""

from __future__ import annotations

import argparse
import json
import sys
import uuid
import urllib.error
import urllib.request
from dataclasses import dataclass

_UNSET = object()
CHECKS = 0


def check(condition: bool, message: str, detail: object = None) -> None:
    global CHECKS
    CHECKS += 1
    if condition:
        print(f"  ✓ {message}")
        return
    suffix = f": {detail}" if detail is not None else ""
    print(f"  ✗ FAILED: {message}{suffix}", file=sys.stderr)
    raise SystemExit(1)


@dataclass
class Response:
    status: int
    headers: object
    body: bytes

    def json(self) -> object:
        if not self.body:
            return None
        return json.loads(self.body.decode("utf-8"))

    def text(self) -> str:
        return self.body.decode("utf-8")


class Api:
    def __init__(self, base_url: str):
        self.base_url = base_url.rstrip("/")

    def request(
        self,
        method: str,
        path: str,
        *,
        token: str | None = None,
        json_body: object = _UNSET,
        raw_body: bytes | None = None,
        headers: dict[str, str] | None = None,
        expected: int | tuple[int, ...] = (200,),
        timeout: int = 60,
    ) -> Response:
        if isinstance(expected, int):
            expected = (expected,)
        request_headers = dict(headers or {})
        data = raw_body
        if json_body is not _UNSET:
            data = json.dumps(json_body).encode("utf-8")
            request_headers["Content-Type"] = "application/json"
        if token:
            request_headers["Authorization"] = f"Bearer {token}"

        request = urllib.request.Request(
            f"{self.base_url}{path}",
            data=data,
            headers=request_headers,
            method=method,
        )
        try:
            with urllib.request.urlopen(request, timeout=timeout) as response:
                return Response(response.status, response.headers, response.read())
        except urllib.error.HTTPError as error:
            body = error.read()
            if error.code not in expected:
                raise AssertionError(
                    f"{method} {path}: expected {expected}, got {error.code}: {body[:800]!r}"
                ) from None
            return Response(error.code, error.headers, body)
        except urllib.error.URLError as error:
            raise AssertionError(f"{method} {path}: connection failed: {error}") from None


def multipart(
    *,
    file_bytes: bytes,
    filename: str,
    content_type: str,
    fields: dict[str, str],
) -> tuple[bytes, str]:
    boundary = f"----ShoppingListE2E{uuid.uuid4().hex}"
    body = bytearray()
    for name, value in fields.items():
        body.extend(
            f'--{boundary}\r\nContent-Disposition: form-data; name="{name}"\r\n\r\n'.encode()
        )
        body.extend(value.encode())
        body.extend(b"\r\n")
    body.extend(
        (
            f'--{boundary}\r\nContent-Disposition: form-data; name="file"; '
            f'filename="{filename}"\r\nContent-Type: {content_type}\r\n\r\n'
        ).encode()
    )
    body.extend(file_bytes)
    body.extend(f"\r\n--{boundary}--\r\n".encode())
    return bytes(body), f"multipart/form-data; boundary={boundary}"


def user_payload(email: str, password: str, label: str) -> dict[str, str]:
    return {
        "eMail": email,
        "firstName": f"E2E {label}",
        "lastName": "User",
        "username": f"e2e-{label}-{uuid.uuid4().hex[:8]}",
        "password": password,
    }


def register(api: Api, label: str) -> tuple[dict[str, object], str]:
    email = f"e2e-{label}-{uuid.uuid4().hex}@example.test"
    password = "E2ePassword123!"
    response = api.request(
        "POST", "/users/register", json_body=user_payload(email, password, label)
    )
    check(response.status == 200, f"{label} registration returns 200", response.body)
    user = response.json()
    assert isinstance(user, dict)
    check(bool(user.get("id")), f"{label} registration returned an id")
    check("token" not in user, f"{label} registration does not leak a token")
    check(
        not any(key.lower() in {"passwordhash", "salt", "role", "externalid"} for key in user),
        f"{label} registration exposes no credential/internal fields",
        user,
    )
    return user, password


def authenticate(api: Api, user: dict[str, object], password: str) -> str:
    response = api.request(
        "POST",
        "/users/authenticate",
        json_body={"email": user.get("eMail") or user.get("email"), "password": password},
    )
    check(response.status == 200, f"authentication for {user.get('username')} returns 200")
    payload = response.json()
    assert isinstance(payload, dict)
    token = payload.get("token")
    check(isinstance(token, str) and token.count(".") == 2, "authentication returns a JWT")
    return token


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--base-url", required=True, help="API base URL, e.g. http://127.0.0.1:15678")
    args = parser.parse_args()
    api = Api(args.base_url)

    print("▶ Health and anonymous routes")
    check(api.request("HEAD", "/users/test").status == 200, "HEAD /users/test returns 200")
    check(
        api.request("GET", "/users/test", expected=(401, 405)).status != 200,
        "GET /users/test does not report healthy",
    )
    swagger = api.request("GET", "/swagger/v1/swagger.json")
    swagger_doc = swagger.json()
    check(swagger.status == 200 and isinstance(swagger_doc, dict), "Swagger JSON is served")
    swagger_paths = {path.lower() for path in (swagger_doc.get("paths") or {})}
    check(
        "/users/register" in swagger_paths,
        "Swagger exposes the registration route",
    )
    check(
        api.request("GET", "/shopping/lists", expected=401).status == 401,
        "anonymous list access is rejected",
    )

    print("▶ Users, contacts, and authentication")
    owner, owner_password = register(api, "owner")
    duplicate = api.request(
        "POST",
        "/users/register",
        json_body=user_payload(
            str(owner.get("eMail") or owner.get("email")), "E2ePassword123!", "owner"
        ),
        expected=409,
    )
    check(duplicate.status == 409, "duplicate registration returns 409")
    owner_token = authenticate(api, owner, owner_password)
    owner_id = str(owner["id"])

    member, member_password = register(api, "member")
    member_token = authenticate(api, member, member_password)
    member_id = str(member["id"])

    check(
        api.request("GET", f"/users/{owner_id}", token=owner_token).status == 200,
        "owner can read their own user",
    )
    check(
        api.request("GET", f"/users/{owner_id}", token=member_token, expected=403).status == 403,
        "unrelated user cannot read another user",
    )
    check(
        api.request("GET", "/users/all", token=owner_token, expected=403).status == 403,
        "non-admin cannot list all users",
    )

    contact = api.request(
        "POST",
        "/users/contact",
        token=owner_token,
        json_body={"User": {"Id": member_id}, "Type": 0},
    )
    check(contact.status == 200, "owner can add a contact")
    contacts = api.request("GET", "/users/contacts", token=owner_token).json()
    check(
        isinstance(contacts, list)
        and any((entry.get("user") or {}).get("id") == member_id for entry in contacts),
        "contact list contains the added user",
    )
    check(
        api.request("DELETE", f"/users/contact/{member_id}", token=owner_token).status == 200,
        "owner can remove a contact",
    )

    contact_share = api.request("POST", "/users/generate_share_id", token=member_token)
    check(contact_share.status == 200, "member can generate a contact share id")
    contact_share_id = contact_share.text()
    check(contact_share_id and '"' not in contact_share_id, "contact share id is bare text/plain")
    added_contact = api.request(
        "POST",
        "/users/contact_share_id",
        token=owner_token,
        json_body={"Item1": contact_share_id},
    )
    check(added_contact.status == 200, "owner can add a contact by share id")
    looked_up_contact = api.request(
        "GET", f"/users/contact_share_id/{contact_share_id}", token=owner_token
    )
    check(looked_up_contact.status == 200, "contact share id resolves")
    check(
        api.request("DELETE", f"/users/contact/{member_id}", token=owner_token).status == 200,
        "owner can remove the contact added by share id",
    )

    fcm_token = f"e2e-fcm-{uuid.uuid4().hex}"
    check(
        api.request(
            "POST", "/users/register_fcm_token", token=owner_token, json_body={"Item1": fcm_token}
        ).status
        == 200,
        "FCM token registration works",
    )
    check(
        api.request(
            "POST",
            "/users/unregister_fcm_token",
            token=owner_token,
            json_body={"Item1": fcm_token},
        ).status
        == 200,
        "FCM token unregistration works",
    )

    print("▶ Shopping list lifecycle and authorization")
    created = api.request(
        "POST",
        "/shopping/list",
        token=owner_token,
        json_body={
            "Name": "E2E shared list",
            "Category": "Test",
            "DateString": "",
            "Notes": "initial notes",
            "ProductList": [
                {"Item": {"Name": "Milk"}, "Count": 2, "Checked": False},
            ],
        },
    )
    check(created.status == 200, "owner can create a list")
    created_list = created.json()
    assert isinstance(created_list, dict)
    sync_id = str(created_list["syncId"])
    check(bool(sync_id), "created list has a sync id")
    check(
        any(item.get("item", {}).get("name") == "Milk" for item in created_list.get("productList", [])),
        "created list contains the product",
    )

    fetched = api.request("GET", f"/shopping/list/{sync_id}", token=owner_token)
    check(fetched.status == 200, "owner can read the list")
    check(
        api.request(
            "PATCH",
            "/shopping/listproperty",
            token=owner_token,
            json_body={"Item1": sync_id, "Item2": "Notes", "Item3": "updated notes"},
        ).status
        == 200,
        "owner can update list notes",
    )
    check(
        api.request(
            "PATCH",
            "/shopping/product",
            token=owner_token,
            json_body={
                "ShoppingListId": sync_id,
                "NewProduct": {"Item": {"Name": "Bread"}, "Count": 1, "Checked": False},
            },
        ).status
        == 200,
        "owner can add a product",
    )
    check(
        api.request(
            "PATCH",
            "/shopping/item",
            token=owner_token,
            json_body={
                "ShoppingListId": sync_id,
                "OldItemName": "Bread",
                "NewItem": {"Name": "Whole Grain Bread"},
            },
        ).status
        == 200,
        "owner can rename a product",
    )
    check(
        api.request(
            "DELETE",
            "/shopping/item",
            token=owner_token,
            json_body={"ShoppingListId": sync_id, "ItemName": "Whole Grain Bread"},
        ).status
        == 200,
        "owner can delete a product",
    )

    check(
        api.request(
            "PUT",
            "/shopping/listpermission",
            token=owner_token,
            json_body={"Item1": member_id, "Item2": sync_id, "Item3": "Read"},
        ).status
        == 200,
        "owner can grant read permission",
    )
    check(
        api.request("GET", f"/shopping/list/{sync_id}", token=member_token).status == 200,
        "member can read the shared list",
    )
    check(
        api.request(
            "PATCH",
            "/shopping/listproperty",
            token=member_token,
            json_body={"Item1": sync_id, "Item2": "Notes", "Item3": "forbidden"},
            expected=403,
        ).status
        == 403,
        "read-only member cannot update the list",
    )
    permissions = api.request(
        "GET", f"/shopping/listpermission/{sync_id}", token=owner_token
    ).json()
    check(isinstance(permissions, list) and len(permissions) >= 2, "permissions include both users")
    member_permission = api.request(
        "GET", f"/shopping/listpermission/{sync_id}/{member_id}", token=owner_token
    )
    check(member_permission.status == 200 and member_permission.text() == "Read", "member permission is Read")

    share = api.request("POST", f"/shopping/generate_share_id/{sync_id}", token=owner_token)
    check(share.status == 200 and '"' not in share.text(), "list share id is bare text/plain")
    guest, guest_password = register(api, "guest")
    guest_token = authenticate(api, guest, guest_password)
    added_by_share = api.request(
        "POST",
        "/shopping/list_share_id",
        token=guest_token,
        json_body={"Item1": share.text()},
    )
    check(added_by_share.status == 200 and added_by_share.text() == sync_id, "guest joins by share id")
    check(
        api.request("GET", f"/shopping/list/{sync_id}", token=guest_token).status == 200,
        "guest can read the shared list",
    )
    check(
        api.request("GET", f"/shopping/list_share_id/{share.text()}", token=guest_token).text()
        == sync_id,
        "share id resolves to the list",
    )

    print("▶ Profile pictures and password changes")
    picture_bytes = b"\xff\xd8\xff\xe0" + uuid.uuid4().bytes[:64] + b"\xff\xd9"
    multipart_body, multipart_content_type = multipart(
        file_bytes=picture_bytes,
        filename="profile.jpg",
        content_type="image/jpeg",
        fields={"jsonString": json.dumps({"x": 1, "y": 2, "scale": 1.25, "rotation": 0})},
    )
    upload = api.request(
        "POST",
        "/users/profile_picture",
        token=owner_token,
        raw_body=multipart_body,
        headers={"Content-Type": multipart_content_type},
    )
    check(upload.status == 200, "owner can upload a profile picture")
    downloaded = api.request("GET", f"/users/profile_picture/{owner_id}", token=owner_token)
    check(downloaded.status == 200, "owner can download their profile picture")
    check(downloaded.body == picture_bytes, "profile picture bytes round-trip")
    check(downloaded.headers.get_content_type() == "image/jpeg", "profile picture content type is preserved")
    info = api.request("GET", f"/users/profile_picture_info/{owner_id}", token=owner_token)
    check(info.status == 200 and bool(info.json().get("id")), "profile picture metadata is served")
    check(
        api.request(
            "POST",
            "/users/profile_picture_transformation",
            token=owner_token,
            json_body={"X": 9, "Y": 8, "Scale": 1.5, "Rotation": 0.25},
        ).status
        == 200,
        "profile picture transformation is accepted",
    )
    last_change = api.request("GET", "/users/profile_picture_lastchange", token=owner_token).json()
    check(
        isinstance(last_change, list)
        and any(entry.get("userId") == owner_id for entry in last_change),
        "profile picture timestamp lists the owner",
    )
    check(
        api.request("DELETE", "/users/profile_picture", token=owner_token).status == 200,
        "owner can delete a profile picture",
    )
    check(
        api.request(
            "GET", f"/users/profile_picture/{owner_id}", token=owner_token, expected=404
        ).status
        == 404,
        "deleted profile picture returns 404",
    )

    check(
        api.request(
            "PATCH", "/users/password", token=owner_token, json_body="NewE2ePassword123!"
        ).status
        == 200,
        "owner can change their password",
    )
    check(
        api.request(
            "POST",
            "/users/authenticate",
            json_body={"email": owner.get("eMail") or owner.get("email"), "password": owner_password},
            expected=400,
        ).status
        == 400,
        "old password is rejected",
    )
    owner_token = authenticate(api, owner, "NewE2ePassword123!")

    print("▶ Persistence fixtures for database checks")
    persisted_list = api.request(
        "POST",
        "/shopping/list",
        token=owner_token,
        json_body={
            "Name": "E2E persistence list",
            "Category": "Test",
            "DateString": "",
            "Notes": "left in place for SQL checks",
            "ProductList": [],
        },
    )
    check(persisted_list.status == 200, "create a list that remains for SQL checks")
    persisted_picture, persisted_content_type = multipart(
        file_bytes=picture_bytes,
        filename="persist.jpg",
        content_type="image/jpeg",
        fields={},
    )
    check(
        api.request(
            "POST",
            "/users/profile_picture",
            token=owner_token,
            raw_body=persisted_picture,
            headers={"Content-Type": persisted_content_type},
        ).status
        == 200,
        "leave a profile picture in place for SQL checks",
    )
    check(
        api.request(
            "DELETE",
            f"/shopping/list/{sync_id}?deleteForEveryone=true",
            token=owner_token,
        ).status
        == 200,
        "owner can delete the shared list",
    )
    check(
        api.request("GET", f"/shopping/list/{sync_id}", token=owner_token, expected=404).status
        == 404,
        "deleted list returns 404",
    )

    print(f"✅ API flow passed ({CHECKS} checks)")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except AssertionError as exc:
        print(f"  ✗ FAILED: {exc}", file=sys.stderr)
        raise SystemExit(1)
