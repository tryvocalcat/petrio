(function () {
  "use strict";
  const $ = id => document.getElementById(id);
  const providerIcons = { GitHub: "github", LinkedIn: "linkedin", Mastodon: "mastodon", Bluesky: "bluesky" };
  let session, tab = "pending", nextPage = null, provider = null, toastTimer, posts = [], syncing = false;

  PetrioIcons.hydrate();

  async function api(path, body, method = "POST") {
    const response = await fetch(path, body === undefined ? { cache: "no-store" } : {
      method, headers: { "Content-Type": "application/json", "X-CSRF-Token": session.csrf },
      body: JSON.stringify(body),
    });
    if (response.status === 204) return null;
    const result = await response.json().catch(() => ({}));
    if (!response.ok) {
      const error = new Error(result.detail || "Something went wrong. Please try again.");
      error.status = response.status;
      throw error;
    }
    return result;
  }

  function toast(text, error = false) {
    clearTimeout(toastTimer);
    $("toast").textContent = text;
    $("toast").classList.toggle("error", error);
    $("toast").hidden = false;
    toastTimer = setTimeout(() => { $("toast").hidden = true; }, 4000);
  }

  function colorFor(name) {
    let hash = 0;
    for (const character of name) hash = (hash * 31 + character.codePointAt(0)) >>> 0;
    return `c${hash % 6}`;
  }

  function initial(name) {
    const letter = [...(name || "?").trim()].find(character => /\p{L}|\p{N}/u.test(character));
    return (letter || "?").toUpperCase();
  }

  function element(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined) node.textContent = text;
    return node;
  }

  function icon(name) {
    const node = element("span", "icon small");
    node.innerHTML = PetrioIcons.svg(name);
    return node;
  }

  const relative = new Intl.RelativeTimeFormat(undefined, { numeric: "auto" });
  function ago(value) {
    const seconds = (Date.parse(value) - Date.now()) / 1000;
    for (const [unit, size] of [["year", 31536000], ["month", 2592000], ["week", 604800], ["day", 86400], ["hour", 3600], ["minute", 60]]) {
      if (Math.abs(seconds) >= size) return relative.format(Math.round(seconds / size), unit);
    }
    return "just now";
  }

  function show(view) {
    for (const id of ["login", "forbidden", "dashboard"]) $(id).hidden = id !== view;
    $("main").setAttribute("aria-busy", "false");
  }

  async function loadSummary() {
    const summary = await api("/api/admin/summary");
    $("stat-pending").textContent = summary.pending;
    $("stat-published").textContent = summary.published;
    $("stat-blocked").textContent = summary.blocked;
    $("tab-pending").textContent = summary.pending ? String(summary.pending) : "";
    const delivery = $("stat-delivery-value");
    delivery.textContent = summary.failed
      ? `${summary.failed} failed · ${summary.queued} queued`
      : summary.queued ? `${summary.queued} on the way` : "All delivered";
    $("stat-delivery").classList.toggle("warn", summary.failed > 0);
    document.title = summary.pending ? `(${summary.pending}) Moderation · Petrio` : "Moderation · Petrio";
  }

  async function loadDatabaseSize() {
    const info = await api("/api/admin/database");
    const units = ["B", "KiB", "MiB", "GiB", "TiB"];
    let size = info.sizeBytes, unit = 0;
    while (size >= 1024 && unit < units.length - 1) { size /= 1024; unit++; }
    $("database-size").textContent = `${new Intl.NumberFormat(undefined, { maximumFractionDigits: unit ? 1 : 0 }).format(size)} ${units[unit]}`;
  }

  function emptyState() {
    const empty = element("div", "empty");
    const messages = {
      pending: ["sparkles", "All caught up", "New comments that need your review will show up here."],
      visible: ["message", "No published comments yet", "Approved comments will be listed here."],
      blocked: ["check", "Nobody is blocked", "People you block won't be able to comment or like."],
      posts: ["message", "No posts found", "Refresh the post list or try a different search."],
    };
    const [iconName, title, text] = messages[tab];
    empty.append(icon(iconName), element("strong", "", title), element("p", "", text));
    return empty;
  }

  function commentCard(comment) {
    const card = element("article", "card");
    const avatar = element("div", `avatar ${colorFor(comment.name)}`, initial(comment.name));
    avatar.setAttribute("aria-hidden", "true");
    const body = element("div", "card-body");

    const meta = element("div", "meta");
    const name = element(comment.profile ? "a" : "span", "name", comment.name);
    if (comment.profile) {
      name.href = comment.profile;
      name.target = "_blank";
      name.rel = "noopener noreferrer";
    }
    const via = element("span", "via");
    via.append(icon(providerIcons[comment.via] || "globe"), document.createTextNode(comment.via));
    const time = element("time", "", ago(comment.published));
    time.dateTime = comment.published;
    time.title = new Date(comment.published).toLocaleString();
    if (comment.source && URL.canParse(comment.source) &&
        ["https:", "http:"].includes(new URL(comment.source).protocol)) {
      const source = element("a", "comment-time");
      source.href = comment.source;
      source.target = "_blank";
      source.rel = "noopener noreferrer";
      source.setAttribute("aria-label", `Open original comment, ${time.textContent}`);
      source.append(time);
      meta.append(name, via, element("span", "dot"), source);
    } else {
      meta.append(name, via, element("span", "dot"), time);
    }

    const article = element("div", "article");
    const link = element("a", "", comment.threadTitle);
    link.href = comment.threadUrl;
    link.target = "_blank";
    link.rel = "noopener noreferrer";
    article.append("on ", link);

    const content = element("div", "content");
    // Comment HTML is sanitized by the server.
    content.innerHTML = comment.content;

    const actions = element("div", "actions");
    if (comment.status === "pending") {
      actions.append(action("primary", "check", "Approve", card, async () => {
        await api(`/api/admin/comments/${encodeURIComponent(comment.id)}/approve`, {});
        return "Approved. It's live and on its way to the Fediverse.";
      }));
    }
    actions.append(action("ghost", "trash", "Remove", card, async () => {
      await api(`/api/admin/comments/${encodeURIComponent(comment.id)}/remove`, {});
      return "Comment removed.";
    }));
    actions.append(element("span", "spacer"));
    actions.append(action("danger", "ban", "Block author", card, async () => {
      if (!confirm(`Block ${comment.name}? All their comments and likes will be removed, and they won't be able to participate again.`)) return null;
      await api(`/api/admin/comments/${encodeURIComponent(comment.id)}/block`, {});
      return `${comment.name} is blocked.`;
    }));

    body.append(meta, article, content, actions);
    card.append(avatar, body);
    return card;
  }

  function action(kind, iconName, label, card, perform) {
    const button = element("button", `btn ${kind} small`);
    button.type = "button";
    button.append(icon(iconName), document.createTextNode(label));
    button.addEventListener("click", async () => {
      for (const other of card.querySelectorAll("button")) other.disabled = true;
      try {
        const message = await perform();
        if (message === null) return;
        card.classList.add("leaving");
        setTimeout(() => {
          card.remove();
          if (!$("list").children.length) $("list").append(emptyState());
        }, 250);
        toast(message);
        await loadSummary();
      } catch (error) {
        toast(error.message, true);
      } finally {
        for (const other of card.querySelectorAll("button")) other.disabled = false;
      }
    });
    return button;
  }

  function blockedRow(author) {
    const row = element("div", "blocked-row");
    const avatar = element("div", `avatar ${colorFor(author.name)}`, initial(author.name));
    avatar.setAttribute("aria-hidden", "true");
    const who = element("div", "who");
    who.append(element("strong", "", author.name), element("span", "", author.actor));
    const unblock = element("button", "btn ghost small", "Unblock");
    unblock.type = "button";
    unblock.addEventListener("click", async () => {
      unblock.disabled = true;
      try {
        await api(`/api/admin/blocked?actor=${encodeURIComponent(author.actor)}`, {}, "DELETE");
        row.remove();
        if (!$("list").children.length) $("list").append(emptyState());
        toast(`${author.name} can participate again.`);
        await loadSummary();
      } catch (error) {
        toast(error.message, true);
        unblock.disabled = false;
      }
    });
    row.append(avatar, who, unblock);
    return row;
  }

  function renderPosts() {
    if (tab !== "posts") return;
    const query = $("post-search").value.trim().toLocaleLowerCase();
    const matches = posts.filter(post => post.title.toLocaleLowerCase().includes(query));
    const list = $("list");
    list.replaceChildren(...matches.map(post => {
      const card = element("article", "post-card");
      const details = element("div", "post-details");
      const title = element("a", "post-title", post.title);
      title.href = post.url;
      title.target = "_blank";
      title.rel = "noopener noreferrer";
      const info = element("p", "post-help",
        `${post.comments} comments · ${post.likes} likes · ${post.checked ? `Checked ${ago(post.checked)}` : "Not checked yet"}`);
      details.append(title, info);
      if (post.error) details.append(element("p", "post-error", post.error));
      const button = element("button", "btn ghost small", "Check replies");
      button.type = "button";
      button.disabled = syncing;
      button.addEventListener("click", () => syncPosts([post]));
      card.append(details, button);
      return card;
    }));
    if (!matches.length) list.append(emptyState());
    $("more").hidden = true;
  }

  async function syncPosts(selected) {
    if (syncing || !selected.length) return;
    syncing = true;
    $("sync-all").disabled = true;
    $("refresh-posts").disabled = true;
    let checked = 0, skipped = 0, failed = 0;
    try {
      for (let i = 0; i < selected.length; i++) {
        const post = selected[i];
        post.error = null;
        $("sync-progress").textContent = `Checking ${i + 1} of ${selected.length}: ${post.title}`;
        renderPosts();
        try {
          const result = await api(`/api/admin/posts/${encodeURIComponent(post.id)}/sync`, {});
          if (result.checked) {
            checked++;
            post.checked = new Date().toISOString();
          } else {
            skipped++;
          }
        } catch (error) {
          failed++;
          post.error = `Check failed: ${error.message}`;
        }
        if (i + 1 < selected.length) await new Promise(resolve => setTimeout(resolve, 1000));
      }
      const result = `Checked ${checked}; recently checked ${skipped}; failed ${failed}.`;
      $("sync-progress").textContent = result;
      toast(result, failed > 0);
      await loadSummary();
    } finally {
      syncing = false;
      $("sync-all").disabled = false;
      $("refresh-posts").disabled = false;
      renderPosts();
    }
  }

  async function loadList(offset = 0) {
    const list = $("list");
    const selectedTab = tab;
    $("post-tools").hidden = tab !== "posts";
    if (!offset) list.replaceChildren(element("div", "skeleton"), element("div", "skeleton"));
    if (selectedTab === "posts") {
      if (syncing && posts.length) {
        renderPosts();
        return;
      }
      const loaded = await api("/api/posts");
      if (tab !== selectedTab) return;
      posts = loaded;
      renderPosts();
      nextPage = null;
      return;
    } else if (selectedTab === "blocked") {
      const authors = await api("/api/admin/blocked");
      if (tab !== selectedTab) return;
      list.replaceChildren(...authors.map(blockedRow));
      nextPage = null;
    } else {
      const page = await api(`/api/admin/comments?status=${selectedTab}&offset=${offset}`);
      if (tab !== selectedTab) return;
      if (!offset) list.replaceChildren();
      list.append(...page.comments.map(commentCard));
      nextPage = page.next ?? null;
    }
    if (!list.children.length) list.append(emptyState());
    $("more").hidden = nextPage === null;
  }

  function selectTab(name) {
    tab = name;
    for (const button of document.querySelectorAll("[data-tab]")) {
      button.setAttribute("aria-selected", String(button.dataset.tab === name));
    }
    loadList().catch(error => toast(error.message, true));
  }

  async function signIn(hint) {
    const response = await api(`/auth/${provider}/start`, { admin: true, hint });
    location.href = response.url;
  }

  for (const button of document.querySelectorAll("[data-provider]")) {
    button.addEventListener("click", async () => {
      provider = button.dataset.provider;
      for (const other of document.querySelectorAll("[data-provider]")) other.classList.toggle("selected", other === button);
      const needsHandle = provider === "mastodon" || provider === "bluesky";
      $("handle-form").hidden = !needsHandle;
      if (!needsHandle) {
        try { await signIn(null); } catch (error) { toast(error.message, true); }
        return;
      }
      $("handle-label").textContent = provider === "mastodon" ? "Your Mastodon server" : "Your Bluesky handle";
      $("handle").placeholder = provider === "mastodon" ? "hachyderm.io" : "you.bsky.social";
      $("handle").focus();
    });
  }
  const continueWithHandle = async () => {
    const value = $("handle").value.trim().replace(/^@/, "");
    if (!value) return $("handle").focus();
    $("handle-go").disabled = true;
    try { await signIn(value); } catch (error) { toast(error.message, true); $("handle-go").disabled = false; }
  };
  $("handle-go").addEventListener("click", continueWithHandle);
  $("handle").addEventListener("keydown", event => {
    if (event.key === "Enter") { event.preventDefault(); continueWithHandle(); }
  });

  for (const button of document.querySelectorAll("[data-tab]")) button.addEventListener("click", () => selectTab(button.dataset.tab));
  for (const button of document.querySelectorAll("[data-go]")) button.addEventListener("click", () => selectTab(button.dataset.go));
  $("more").addEventListener("click", () => loadList(nextPage).catch(error => toast(error.message, true)));
  $("post-search").addEventListener("input", renderPosts);
  $("sync-all").addEventListener("click", () => syncPosts(posts).catch(error => toast(error.message, true)));
  $("refresh-posts").addEventListener("click", async () => {
    $("refresh-posts").disabled = true;
    $("sync-all").disabled = true;
    try {
      const result = await api("/api/admin/posts/refresh", {});
      posts = await api("/api/posts");
      renderPosts();
      toast(`Post list refreshed: ${result.count} articles.`);
    } catch (error) {
      toast(error.message, true);
    } finally {
      $("refresh-posts").disabled = false;
      $("sync-all").disabled = false;
    }
  });
  $("database-backup").addEventListener("click", async () => {
    const button = $("database-backup");
    button.disabled = true;
    try {
      const response = await fetch("/api/admin/database/backup", {
        method: "POST", headers: { "X-CSRF-Token": session.csrf }, cache: "no-store",
      });
      if (!response.ok) {
        const result = await response.json().catch(() => ({}));
        throw new Error(result.detail || "The database backup could not be downloaded.");
      }
      const url = URL.createObjectURL(await response.blob());
      const link = document.createElement("a");
      link.href = url;
      link.download = "petrio-backup.sqlite";
      link.click();
      setTimeout(() => URL.revokeObjectURL(url), 60000);
      toast("Database backup downloaded. Store it securely.");
      await loadDatabaseSize();
    } catch (error) {
      toast(error.message, true);
    } finally {
      button.disabled = false;
    }
  });

  async function logout() {
    await api("/api/logout", {});
    location.reload();
  }
  $("logout").addEventListener("click", logout);
  $("forbidden-logout").addEventListener("click", logout);

  document.addEventListener("visibilitychange", () => {
    if (document.visibilityState === "visible" && !$("dashboard").hidden) {
      loadSummary().catch(() => {});
      if (tab === "pending") loadList().catch(() => {});
    }
  });

  async function initialize() {
    session = await api("/api/session");
    for (const button of document.querySelectorAll("[data-provider]")) {
      button.disabled = !session.providers.includes(button.dataset.provider);
    }
    if (!session.user) return show("login");
    if (!session.admin) {
      $("forbidden-name").textContent = session.user.name;
      return show("forbidden");
    }
    $("me").hidden = false;
    $("me-name").textContent = session.user.name;
    $("me-avatar").textContent = initial(session.user.name);
    $("me-avatar").classList.add(colorFor(session.user.name));
    show("dashboard");
    loadDatabaseSize().catch(error => {
      $("database-size").textContent = "Unavailable";
      toast(error.message, true);
    });
    await loadSummary();
    await loadList();
  }
  initialize().catch(error => toast(error.message, true));
})();
