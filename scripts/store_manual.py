"""Change only targetPublishMode on the pinned pre-upload draft. No ingestion or file writes."""
import json
from urllib.error import HTTPError
from urllib.request import Request

import store_audit as store


def set_manual(access):
    before = store.audit(access)
    draft = before.draft
    store.require(not before.has_v2 and before.pending_images == 116 and draft.get("status") == "PendingCommit",
                  "Expected the reviewed image-only draft 60.")
    if draft.get("targetPublishMode") == "Manual":
        store.report("Draft 60 already uses Manual. No change needed.")
        return
    store.require(draft.get("targetPublishMode") == "Immediate", "Unexpected publication schedule.")
    draft_id = store.check_ids(store.request("Recheck submission IDs", store.app_url, bearer=access))
    url = f"{store.app_url}/submissions/{draft_id}"
    fresh = store.request("Recheck draft", url, bearer=access)
    store.require(store.metadata(fresh) == store.metadata(draft) and str(fresh.get("id")) == draft_id,
                  "Draft changed. No update attempted.")
    updated = dict(fresh, targetPublishMode="Manual")
    req = Request(url, method="PUT", data=json.dumps(updated, allow_nan=False).encode(),
                  headers={"Authorization": "Bearer " + access, "Content-Type": "application/json"})
    try:
        with store.http.open(req, timeout=60) as response:
            store.require(response.status == 200, "Unconfirmed update. Verify draft 60 before retrying.")
    except HTTPError as error:
        raise SystemExit(f"Draft update HTTP {error.code}. Verify draft 60 before retrying.") from None
    except Exception as error:
        raise SystemExit(f"Unconfirmed update ({type(error).__name__}). Verify draft 60 before retrying.") from None

    after = store.audit(access)
    store.require(store.metadata(after.draft) == store.metadata(updated) and after.archive == before.archive,
                  "Unexpected readback. Inspect draft 60 before making any other change.")
    store.report("Verified Immediate to Manual only. Packages, listings and staged ZIP unchanged. No submission.")


if __name__ == "__main__":
    set_manual(store.authenticate())
