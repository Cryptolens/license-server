(function () {
    const section = document.getElementById(window.location.hash.slice(1));
    const card = section?.matches('section[id^="seats-"]') && section.closest(".license-card");
    if (card) {
        card.open = true;
        const notice = document.querySelector('.license-list > [role="status"]');
        if (notice) (section.querySelector(".seat-heading") || section.querySelector("h2")).after(notice);
    }

    async function submitAction(event) {
        event.preventDefault();
        const form = event.currentTarget;
        const submit = form.querySelector('button[type="submit"]');
        if (submit.disabled) return;

        const status = form.querySelector('[role="status"]');
        const headers = { "Accept": "text/plain" };
        let body;
        if (form.id === "license-import") {
            const file = form.elements.file.files[0];
            if (!file || !file.size || file.size > 8 * 1024 * 1024) {
                status.textContent = "Choose a nonempty .skm file of up to 8 MiB.";
                return;
            }
            headers["Content-Type"] = "application/octet-stream";
            headers["X-License-Filename"] = encodeURIComponent(file.name);
            headers["X-Admin-Password"] = encodeURIComponent(form.elements.password.value);
            body = file;
        } else {
            body = new URLSearchParams(new FormData(form));
        }

        const cancel = form.querySelector('button[type="button"]');
        submit.disabled = true;
        if (cancel) cancel.disabled = true;
        status.textContent = form.id === "license-import" ? "Importing..." : "Saving...";
        try {
            const response = await fetch(form.getAttribute("action"), { method: "POST", headers, body });
            if (response.status === 204) {
                form.reset();
                // The same action can succeed twice in a row at the same URL.
                window.history.replaceState(null, "", response.headers.get("Location") || "/licenses?change=imported");
                window.location.reload();
                return;
            }
            status.textContent = response.headers.get("Content-Type")?.startsWith("text/plain")
                ? await response.text() : "The server could not complete this action.";
            if (response.status === 403) form.elements.password.focus();
        } catch {
            status.textContent = "The server could not be reached. Check the Licenses page before retrying.";
        } finally {
            submit.disabled = false;
            if (cancel) cancel.disabled = false;
        }
    }

    const actions = document.querySelectorAll(".license-action");
    if (!actions.length) return;

    const dialog = document.createElement("dialog");
    const title = document.createElement("h2");
    title.id = "license-action-title";
    dialog.id = "license-action-dialog";
    dialog.setAttribute("aria-labelledby", title.id);
    dialog.append(title);
    document.body.append(dialog);

    let opener;
    dialog.addEventListener("cancel", function (event) {
        if (dialog.querySelector('button[type="submit"]:disabled')) event.preventDefault();
    });
    dialog.addEventListener("close", function () {
        const form = dialog.querySelector("form");
        form.reset();
        form.querySelector('[role="status"]').textContent = "";
        form.remove();
        opener.focus();
    });

    for (const action of actions) {
        const form = action.querySelector("form");
        if (form.id === "activity-export" || form.id === "feature-events-export") {
            // Let the browser stream the attachment directly to its downloads folder.
            form.addEventListener("submit", () => setTimeout(() => dialog.open ? dialog.close() : form.reset(), 0));
        } else {
            form.addEventListener("submit", submitAction);
        }
        if (typeof dialog.showModal !== "function") {
            action.hidden = false;
            continue;
        }

        const summary = action.querySelector("summary");
        const trigger = document.createElement("button");
        trigger.type = "button";
        trigger.className = summary.className;
        trigger.textContent = summary.textContent;
        trigger.setAttribute("aria-haspopup", "dialog");
        trigger.setAttribute("aria-controls", dialog.id);
        action.replaceWith(trigger);

        const cancel = document.createElement("button");
        cancel.type = "button";
        cancel.className = "btn btn-default";
        cancel.textContent = "Cancel";
        cancel.addEventListener("click", () => dialog.close());
        form.querySelector(".action-buttons").prepend(cancel);

        trigger.addEventListener("click", function () {
            opener = trigger;
            title.textContent = trigger.textContent;
            dialog.append(form);
            dialog.showModal();
        });
    }
}());
