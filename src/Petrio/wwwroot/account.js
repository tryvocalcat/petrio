(function () {
  "use strict";
  const $ = id => document.getElementById(id);
  let session, provider, next = null;

  PetrioIcons.hydrate();

  async function api(path, body, method = "POST") {
    const response = await fetch(path, body === undefined ? { cache: "no-store" } : {
      method, headers: { "Content-Type": "application/json", "X-CSRF-Token": session.csrf },
      body: JSON.stringify(body),
    });
    if (response.status === 204) return null;
    const result = await response.json().catch(() => ({}));
    if (!response.ok) throw new Error(result.detail || "Something went wrong. Please try again.");
    return result;
  }

  function status(message, error = false) {
    $("status").textContent = message;
    $("status").classList.toggle("error", error);
    $("status").hidden = !message;
  }

  function element(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined) node.textContent = text;
    return node;
  }

  function card(comment) {
    const article = element("article", "card");
    const body = element("div", "card-body");
    const meta = element("div", "meta");
    const time = element("time", "", new Date(comment.published).toLocaleString());
    time.dateTime = comment.published;
    meta.append(time);
    if (comment.pending) meta.append(element("span", "comment-state", "Waiting for review"));
    const on = element("div", "article");
    const link = element("a", "", comment.threadTitle);
    link.href = comment.threadUrl;
    link.target = "_blank";
    link.rel = "noopener noreferrer";
    on.append("On ", link);
    const content = element("div", "content");
    // Comment HTML is sanitized by the server.
    content.innerHTML = comment.content;
    const actions = element("div", "actions");
    const remove = element("button", "btn danger small", "Delete");
    remove.type = "button";
    remove.addEventListener("click", async () => {
      const message = session.user.via === "Mastodon"
        ? "Delete this post from your Mastodon account and remove it here?"
        : "Delete your comment? Copies on other servers may take a while to disappear.";
      if (!confirm(message)) return;
      remove.disabled = true;
      try {
        await api(`/api/comments/${encodeURIComponent(comment.id)}`, {}, "DELETE");
        await load();
        status("Your comment was deleted.");
      } catch (error) {
        status(error.message, true);
        remove.disabled = false;
      }
    });
    actions.append(remove);
    body.append(meta, on, content, actions);
    article.append(body);
    return article;
  }

  async function load(offset = 0) {
    const page = await api(`/api/me/comments?offset=${offset}`);
    const list = $("list");
    if (!offset) list.replaceChildren();
    list.append(...page.comments.map(card));
    next = page.next ?? null;
    $("more").hidden = next === null;
    if (!list.children.length) {
      const empty = element("div", "empty");
      empty.append(element("strong", "", "No comments yet"),
        element("p", "", "Comments you make or replies Petrio knows about will appear here."));
      list.append(empty);
    }
  }

  async function signIn(hint) {
    const result = await api(`/auth/${provider}/start`, { account: true, hint });
    location.href = result.url;
  }

  for (const button of document.querySelectorAll("[data-provider]")) {
    button.addEventListener("click", async () => {
      provider = button.dataset.provider;
      status("");
      for (const other of document.querySelectorAll("[data-provider]")) other.classList.toggle("selected", other === button);
      const needsHandle = provider === "mastodon" || provider === "bluesky";
      $("handle-form").hidden = !needsHandle;
      if (needsHandle) {
        $("handle-label").textContent = provider === "mastodon" ? "Your Mastodon server" : "Your Bluesky handle";
        $("handle").placeholder = provider === "mastodon" ? "mastodon.social" : "you.bsky.social";
        $("handle").focus();
      } else {
        button.disabled = true;
        try { await signIn(null); } catch (error) { status(error.message, true); button.disabled = false; }
      }
    });
  }

  async function continueWithHandle() {
    const hint = $("handle").value.trim().replace(/^@/, "");
    if (!hint) return $("handle").focus();
    $("handle-go").disabled = true;
    try { await signIn(hint); } catch (error) { status(error.message, true); $("handle-go").disabled = false; }
  }
  $("handle-go").addEventListener("click", continueWithHandle);
  $("handle").addEventListener("keydown", event => {
    if (event.key === "Enter") { event.preventDefault(); continueWithHandle(); }
  });
  $("more").addEventListener("click", async () => {
    $("more").disabled = true;
    try { await load(next); } catch (error) { status(error.message, true); }
    finally { $("more").disabled = false; }
  });
  $("logout").addEventListener("click", async () => {
    $("logout").disabled = true;
    try { await api("/api/logout", {}); location.reload(); }
    catch (error) { status(error.message, true); $("logout").disabled = false; }
  });

  async function initialize() {
    session = await api("/api/session");
    for (const button of document.querySelectorAll("[data-provider]")) {
      button.disabled = !session.providers.includes(button.dataset.provider);
    }
    if (!session.user) {
      $("login").hidden = false;
    } else {
      $("me-name").textContent = `${session.user.name} · ${session.user.via}`;
      $("me-name").title = $("me-name").textContent;
      $("me").hidden = false;
      $("comments").hidden = false;
      await load();
    }
  }
  initialize().catch(error => status(error.message, true)).finally(() => $("main").setAttribute("aria-busy", "false"));
})();
