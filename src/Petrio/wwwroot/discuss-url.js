(function () {
  "use strict";
  const $ = id => document.getElementById(id);
  const draftKey = "petrio-discussion-url";
  let session, provider;

  $("global-account").textContent = `@global@${location.host}`;

  function status(text) {
    $("url-status").textContent = text;
  }

  async function api(path, body) {
    const response = await fetch(path, body === undefined ? { cache: "no-store" } : {
      method: "POST",
      headers: { "Content-Type": "application/json", "X-CSRF-Token": session.csrf },
      body: JSON.stringify(body),
    });
    const result = await response.json().catch(() => ({}));
    if (!response.ok) {
      const validation = result.errors && Object.values(result.errors).flat()[0];
      throw new Error(result.detail || validation || "Something went wrong. Please try again.");
    }
    return result;
  }

  async function openDiscussion() {
    const url = $("discussion-url").value.trim();
    if (!$("url-form").reportValidity()) return;
    if (!URL.canParse(url) || new URL(url).protocol !== "https:") {
      status("Enter a public HTTPS URL.");
      return;
    }
    if (!session.user) {
      try {
        sessionStorage.setItem(draftKey, url);
      } catch {
        status("Your browser could not save this URL for sign-in. Enable session storage and try again.");
        return;
      }
      $("url-signin").hidden = false;
      status("");
      return;
    }
    $("url-submit").disabled = true;
    status("Opening the discussion…");
    try {
      const result = await api("/api/discussions", { url });
      try { sessionStorage.removeItem(draftKey); } catch { /* The discussion is already open. */ }
      location.href = result.url;
    } catch (error) {
      status(error.message);
      $("url-submit").disabled = false;
    }
  }

  async function signIn(hint) {
    if (!$("url-form").reportValidity()) throw new Error("Enter a public HTTPS URL.");
    const url = $("discussion-url").value.trim();
    if (!URL.canParse(url) || new URL(url).protocol !== "https:") {
      throw new Error("Enter a public HTTPS URL.");
    }
    try { sessionStorage.setItem(draftKey, url); }
    catch { throw new Error("Your browser could not save this URL for sign-in. Enable session storage and try again."); }
    const result = await api(`/auth/${provider}/start`, { landing: true, hint });
    location.href = result.url;
  }

  $("url-form").addEventListener("submit", event => {
    event.preventDefault();
    if (session) openDiscussion();
  });
  for (const button of document.querySelectorAll("[data-url-provider]")) {
    button.addEventListener("click", async () => {
      provider = button.dataset.urlProvider;
      status("");
      for (const other of document.querySelectorAll("[data-url-provider]")) other.classList.toggle("selected", other === button);
      const needsHandle = provider === "mastodon" || provider === "bluesky";
      $("url-handle-form").hidden = !needsHandle;
      if (needsHandle) {
        $("url-handle-label").textContent = provider === "mastodon" ? "Your Mastodon server" : "Your Bluesky handle";
        $("url-handle").placeholder = provider === "mastodon" ? "mastodon.social" : "you.bsky.social";
        $("url-handle").focus();
      } else {
        button.disabled = true;
        try { await signIn(null); } catch (error) { status(error.message); button.disabled = false; }
      }
    });
  }
  async function continueWithHandle() {
    const hint = $("url-handle").value.trim().replace(/^@/, "");
    if (!hint) return $("url-handle").focus();
    $("url-handle-go").disabled = true;
    try { await signIn(hint); } catch (error) { status(error.message); $("url-handle-go").disabled = false; }
  }
  $("url-handle-go").addEventListener("click", continueWithHandle);
  $("url-handle").addEventListener("keydown", event => {
    if (event.key === "Enter") { event.preventDefault(); continueWithHandle(); }
  });

  async function initialize() {
    $("url-submit").disabled = true;
    session = await api("/api/session");
    for (const button of document.querySelectorAll("[data-url-provider]")) {
      button.disabled = !session.providers.includes(button.dataset.urlProvider);
    }
    $("url-submit").disabled = false;
    if (new URLSearchParams(location.search).get("continue") === "discussion") {
      const clean = new URL(location.href);
      clean.searchParams.delete("continue");
      history.replaceState(null, "", clean);
      let saved;
      try { saved = sessionStorage.getItem(draftKey); } catch {
        status("Your browser could not restore the URL. Please enter it again.");
        return;
      }
      if (saved) {
        $("discussion-url").value = saved;
        await openDiscussion();
      }
    }
  }
  initialize().catch(error => status(error.message));
})();
