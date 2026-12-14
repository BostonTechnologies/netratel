window.netratelSessionRenewal = {
    async verifyLocal(form, correlation, expectedUserId) {
        const signal = AbortSignal.timeout(30000);
        const options = { method: "POST", credentials: "same-origin", cache: "no-store", redirect: "error", signal };
        try {
            const body = JSON.stringify({ expectedUserId, password: form.querySelector("[data-password]").value,
                code: form.querySelector("[data-code]").value });
            form.reset();
            const response = await fetch(new URL("api/v2/local-auth/reauthenticate", document.baseURI), {
                ...options, body, headers: { "Content-Type": "application/json", "X-NetRatel-Account-Request": "1" }
            });
            if (response.status !== 204 || !form.isConnected) return response.status === 204 ? 401 : response.status;
            const verification = await fetch(new URL("auth/session/local-token", document.baseURI), {
                ...options, method: "GET"
            });
            if (!verification.ok) return verification.status;
            const { token } = await verification.json();
            if (!token || !form.isConnected) return 401;
            const bound = await fetch(new URL("auth/session/local", document.baseURI), {
                ...options, headers: { "X-NetRatel-Session-Renewal": correlation, RequestVerificationToken: token }
            });
            return bound.status;
        } catch {
            return 0;
        }
    },
    async renew(correlation) {
        try {
            const response = await fetch(new URL("auth/session/renew", document.baseURI), {
                method: "POST",
                credentials: "same-origin",
                cache: "no-store",
                redirect: "error",
                headers: { "X-NetRatel-Session-Renewal": correlation },
                signal: AbortSignal.timeout(45000)
            });
            return response.status === 204;
        } catch {
            // The server turns a failed renewal into its existing bounded 401
            // path. This bridge never retries or sends the pending API action.
            return false;
        }
    }
};
