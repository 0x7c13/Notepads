"""Create an empty update or configure a manual hold. Never commit or publish."""
import json
import os
from urllib.error import HTTPError
from urllib.request import Request

import store_audit as store
import store_guard as guard


def configure(access, mode, review):
    before = store.audit(access)
    before.review(review)
    draft = before.draft
    create = mode == "create"
    store.require(mode in ("create", "manual") and create == (draft is None),
                  "Cannot create over an existing submission or configure a missing one.")
    if not create:
        if draft["targetPublishMode"] == "Manual":
            store.report("Already using Manual. No change needed.")
            return
        store.require(draft["targetPublishMode"] == "Immediate", "Unexpected schedule.")
    guard.verify_head()
    fresh = store.recheck(access, before)
    url = store.app_url + "/submissions"
    headers = {"Authorization": "Bearer " + access}
    if create:
        req = Request(url, method="POST", headers=headers)
    else:
        updated = dict(fresh, targetPublishMode="Manual")
        req = Request(url + "/" + before.ids[1], method="PUT", data=json.dumps(updated, allow_nan=False).encode(),
                      headers={**headers, "Content-Type": "application/json"})
    try:
        with store.http.open(req, timeout=60) as response:
            store.require(response.status in (200, 201), "Unconfirmed Store change. Inspect before retrying.")
            result = json.load(response)
    except HTTPError as error:
        raise SystemExit(f"Store HTTP {error.code}. Inspect before retrying.") from None
    except Exception:
        raise SystemExit("Unconfirmed Store change. Inspect before retrying.") from None
    after = store.audit(access)
    store.require(after.ids == (before.ids[0], str(result.get("id"))) and after.archive == before.archive,
                  "Unexpected Store readback. Inspect before further changes.")
    if create:
        store.require(after.draft and not after.version and not after.images, "Unexpected new submission.")
    else:
        store.require(store.metadata(after.draft) == store.metadata(updated), "Unexpected metadata change.")
    store.report("Verified submission setup. No package upload, certification or publication.")


if __name__ == "__main__":
    operation = guard.authorize("create", "manual")
    configure(store.authenticate(), operation, os.environ["STORE_REVIEW"])
