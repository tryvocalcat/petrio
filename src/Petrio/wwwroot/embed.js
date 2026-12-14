(function () {
  "use strict";
  const $ = id => document.getElementById(id);
  const post = new URLSearchParams(location.search).get("post");
  const requestedComment = new URLSearchParams(location.search).get("comment");
  const draftKey = `petrio-draft:${post}`;
  const intentKey = `petrio-intent:${post}`;
  const providerIcons = { GitHub: "github", LinkedIn: "linkedin", Mastodon: "mastodon", Bluesky: "bluesky" };
  let session, thread, nextPage = null, provider = null, parentOrigin = null;
  let replyTarget = null;
  let statusTimer;
  let firstPage = 0;
  const replyLoaders = new Map();
  const mainForm = $("composer");
  const replyForm = mainForm.cloneNode(true);
  replyForm.id = "inline-composer";
  replyForm.classList.add("inline-composer");
  replyForm.querySelector("#signin").remove();
  for (const element of replyForm.querySelectorAll("[id]")) element.id = `inline-${element.id}`;
  replyForm.querySelector("label[for=comment]").htmlFor = "inline-comment";
  replyForm.querySelector("label[for=inline-comment]").textContent = "Write a reply";
  const field = (form, id) => form.querySelector(`#${form === replyForm ? "inline-" : ""}${id}`);
  const requests = new Map([[mainForm, crypto.randomUUID()], [replyForm, crypto.randomUUID()]]);
  let activeForm = mainForm;
  let posting = false;

  PetrioIcons.hydrate();

  async function api(path, body, method = "POST") {
    const response = await fetch(path, body === undefined ? { cache: "no-store" } : {
      method, headers: { "Content-Type": "application/json", "X-CSRF-Token": session.csrf },
      body: JSON.stringify(body),
    });
    if (response.status === 204) return null;
    const result = await response.json().catch(() => ({}));
    if (!response.ok) {
      const validation = result.errors && Object.values(result.errors).flat()[0];
      throw new Error(result.detail || validation || "Something went wrong. Please try again.");
    }
    return result;
  }

  function status(text, error = false) {
    clearTimeout(statusTimer);
    $("status").textContent = text;
    $("status").classList.toggle("error", error);
    $("status").hidden = !text;
    if (text && !error) statusTimer = setTimeout(() => { $("status").hidden = true; sendSize(); }, 6000);
    sendSize();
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

  function avatar(name, extra = "") {
    const element = document.createElement("div");
    element.className = `avatar ${colorFor(name)} ${extra}`.trim();
    element.setAttribute("aria-hidden", "true");
    element.textContent = initial(name);
    return element;
  }

  const relative = new Intl.RelativeTimeFormat(undefined, { numeric: "auto" });
  function ago(value) {
    const seconds = (Date.parse(value) - Date.now()) / 1000;
    const units = [["year", 31536000], ["month", 2592000], ["week", 604800], ["day", 86400], ["hour", 3600], ["minute", 60]];
    for (const [unit, size] of units) {
      if (Math.abs(seconds) >= size) return relative.format(Math.round(seconds / size), unit);
    }
    return "just now";
  }

  function viaBadge(via) {
    const badge = document.createElement("span");
    badge.className = "via";
    const icon = document.createElement("span");
    icon.className = "icon";
    icon.innerHTML = PetrioIcons.svg(providerIcons[via] || "globe");
    const label = document.createElement("span");
    label.textContent = providerIcons[via] ? `via ${via}` : via;
    badge.append(icon, label);
    return badge;
  }

  function saveDraft() {
    try {
      sessionStorage.setItem(draftKey, JSON.stringify({
        content: field(mainForm, "comment").value, request: requests.get(mainForm),
        replyContent: field(replyForm, "comment").value, replyRequest: requests.get(replyForm), replyTarget,
        activeReply: activeForm === replyForm,
      }));
    } catch (error) {
      console.warn("Draft storage unavailable:", error.name);
    }
  }

  function grow(form = activeForm) {
    const box = field(form, "comment");
    box.style.height = "auto";
    box.style.height = `${Math.min(box.scrollHeight, 320)}px`;
    sendSize();
  }

  function updateComposer() {
    const signedIn = !!session.user;
    for (const form of [mainForm, replyForm]) {
      const box = field(form, "comment");
      const hasText = box.value.trim().length > 0;
      field(form, "foot").hidden = !(hasText || document.activeElement === box) ||
        (!$("signin").hidden && activeForm === form);
      field(form, "submit").textContent = signedIn ? "Post" : "Continue";
      field(form, "submit").disabled = !hasText;
    }
    sendSize();
  }

  function renderSession() {
    const signedIn = !!session.user;
    for (const form of [mainForm, replyForm]) {
      const me = field(form, "me");
      me.className = signedIn ? `avatar me signed ${colorFor(session.user.name)}` : "avatar me";
      me.replaceChildren();
      if (signedIn) me.textContent = initial(session.user.name);
      else me.innerHTML = PetrioIcons.svg("user");
      field(form, "hint-line").lastElementChild.textContent = signedIn && session.user.via === "Mastodon"
        ? session.moderated
          ? "Posts from your Mastodon account and mentions the discussion author. It appears here after review."
          : "Posts from your Mastodon account and mentions the discussion author."
        : "Public here and on Mastodon and other Fediverse apps.";
    }
    $("session").hidden = !signedIn;
    if (signedIn) {
      $("session-name").textContent = session.user.name;
      $("session-via").replaceChildren(viaBadge(session.user.via));
    }
    for (const button of document.querySelectorAll("[data-provider]")) {
      const enabled = session.providers.includes(button.dataset.provider);
      button.disabled = !enabled;
      button.title = enabled ? "" : "Not available on this site yet";
    }
    updateComposer();
  }

  function openSignin(reason) {
    saveDraft();
    activeForm.querySelector(".field").append($("signin"));
    $("signin-title").textContent = reason;
    $("signin").hidden = false;
    field(activeForm, "foot").hidden = true;
    $("signin-title").focus();
    sendSize();
  }

  function closeSignin() {
    try { sessionStorage.removeItem(intentKey); } catch { /* Ignore unavailable storage. */ }
    $("signin").hidden = true;
    mainForm.querySelector(".field").append($("signin"));
    $("handle-form").hidden = true;
    provider = null;
    for (const button of document.querySelectorAll("[data-provider]")) button.classList.remove("selected");
    updateComposer();
  }

  function renderComment(comment) {
    const item = document.createElement("li");
    item.className = "comment";
    item.dataset.commentId = comment.id;
    if (comment.removed) {
      const body = document.createElement("div");
      body.className = "comment-body removed-comment";
      body.textContent = "Comment removed";
      item.append(body);
      addReplies(body, comment);
      return item;
    }
    item.append(avatar(comment.name));
    const body = document.createElement("div");
    body.className = "comment-body";

    const meta = document.createElement("div");
    meta.className = "meta";
    const name = document.createElement(comment.profile ? "a" : "span");
    name.className = "name";
    name.textContent = comment.name;
    if (comment.profile) {
      name.href = comment.profile;
      name.target = "_blank";
      name.rel = "nofollow noopener noreferrer";
    }
    const time = document.createElement("time");
    time.dateTime = comment.published;
    time.title = new Date(comment.published).toLocaleString();
    time.textContent = ago(comment.published);
    const separator = document.createElement("span");
    separator.className = "dot";
    const sourceUrl = comment.source && URL.canParse(comment.source) ? new URL(comment.source) : null;
    const remoteSource = sourceUrl && ["https:", "http:"].includes(sourceUrl.protocol) &&
      sourceUrl.origin !== new URL(thread.conversation).origin;
    if (!comment.pending && (remoteSource || sourceUrl?.origin === new URL(thread.conversation).origin)) {
      const source = document.createElement("a");
      source.className = "comment-time";
      source.href = remoteSource ? sourceUrl.href : `/comments/${encodeURIComponent(comment.id)}`;
      source.target = "_blank";
      source.rel = "noopener noreferrer";
      source.setAttribute("aria-label", `${remoteSource ? "Open original comment" : "Open comment permalink"}, ${time.textContent}`);
      source.append(time);
      meta.append(name, viaBadge(comment.via), separator, source);
    } else {
      meta.append(name, viaBadge(comment.via), separator, time);
    }

    const content = document.createElement("div");
    content.className = "content";
    // The API only returns server-sanitized HTML.
    content.innerHTML = comment.content;
    body.append(meta, content);

    {
      const actions = document.createElement("div");
      actions.className = "comment-actions";
      if (!comment.pending) {
        const likeButton = document.createElement("button");
        likeButton.type = "button";
        likeButton.className = "comment-like";
        const updateLike = () => {
          likeButton.setAttribute("aria-pressed", String(comment.liked));
          likeButton.setAttribute("aria-label", `${comment.liked ? "Unlike" : "Like"} ${comment.name}'s comment${comment.likes ? `, ${comment.likes} likes` : ""}`);
          likeButton.innerHTML = `${PetrioIcons.svg("heart")}<span></span>`;
          likeButton.lastElementChild.textContent = comment.likes ? String(comment.likes) : "Like";
        };
        updateLike();
        likeButton.addEventListener("click", () => {
          if (!session.user) {
            try { sessionStorage.setItem(intentKey, `comment:${comment.id}`); } catch { /* Ignore unavailable storage. */ }
            return openSignin("Sign in to like this comment");
          }
          run(likeButton, async () => {
            const result = await api(`/api/comments/${encodeURIComponent(comment.id)}/like`, { liked: !comment.liked });
            comment.liked = result.liked;
            comment.likes = result.likes;
            updateLike();
          });
        });
        actions.append(likeButton);
        const copyLink = document.createElement("button");
        copyLink.type = "button";
        copyLink.className = "small-action";
        copyLink.textContent = "Copy link";
        copyLink.addEventListener("click", () => run(copyLink, async () => {
          const permalink = new URL(`/comments/${encodeURIComponent(comment.id)}`, location.origin).href;
          try {
            await navigator.clipboard.writeText(permalink);
            status("Comment link copied.");
          } catch {
            status(`Could not copy the link. Select and copy it here: ${permalink}`, true);
          }
        }));
        actions.append(copyLink);
        if (!comment.parentId) {
          const reply = document.createElement("button");
          reply.type = "button";
          reply.className = "small-action reply-action";
          reply.textContent = "Reply";
          reply.addEventListener("click", () => {
            if (posting) return status("Please wait for your comment to finish posting.", true);
            if (replyTarget && replyTarget.id !== comment.id && field(replyForm, "comment").value.trim() &&
                !confirm("Discard your draft reply and reply to a different comment?")) return;
            if (replyTarget?.id !== comment.id) {
              field(replyForm, "comment").value = "";
              requests.set(replyForm, crypto.randomUUID());
            }
            closeSignin();
            replyTarget = { id: comment.id, name: comment.name };
            activeForm = replyForm;
            renderReplyTarget();
            body.insertBefore(replyForm, actions.nextSibling);
            saveDraft();
            field(replyForm, "comment").focus();
          });
          actions.append(reply);
        }
      }
      if (comment.pending) {
        const pill = document.createElement("span");
        pill.className = "pill pending";
        pill.innerHTML = PetrioIcons.svg("clock");
        pill.firstChild.classList.add("icon", "small");
        pill.append(comment.via === "Mastodon"
          ? "Public on Mastodon · awaiting review here"
          : "Waiting for review · only you can see this");
        actions.append(pill);
      }
      if (comment.canDelete) {
        const remove = document.createElement("button");
        remove.type = "button";
        remove.className = "small-action";
        remove.textContent = "Delete";
        remove.addEventListener("click", () => run(remove, async () => {
          if (!confirm(comment.via === "Mastodon"
            ? "Delete this post from your Mastodon account and remove it here?"
            : "Delete your comment? Copies on other servers may take a while to disappear.")) return;
          await api(`/api/comments/${encodeURIComponent(comment.id)}`, {}, "DELETE");
          await refresh();
          status("Your comment was deleted.");
        }));
        actions.append(remove);
      }
      body.append(actions);
    }
    item.append(body);
    if (!comment.parentId) addReplies(body, comment);
    return item;
  }

  function renderReplyTarget() {
    field(replyForm, "reply-context").hidden = !replyTarget;
    field(replyForm, "reply-label").textContent = replyTarget ? `Replying to ${replyTarget.name}` : "";
    field(replyForm, "comment").placeholder = "Write a reply…";
    sendSize();
  }

  function placeReplyComposer() {
    if (!replyTarget) return;
    const target = [...$("comments").children].find(item => item.dataset.commentId === replyTarget.id);
    const body = target?.querySelector(":scope > .comment-body");
    const actions = body?.querySelector(":scope > .comment-actions");
    if (actions) body.insertBefore(replyForm, actions.nextSibling);
    else {
      mainForm.after(replyForm);
      field(replyForm, "reply-label").textContent = `Replying to ${replyTarget.name} (comment not on this page)`;
    }
  }

  function addReplies(body, comment) {
    if (!comment.replyCount) return;
    const list = document.createElement("ol");
    list.className = "replies";
    list.setAttribute("aria-label", "Replies");
    list.hidden = true;
    const toggle = document.createElement("button");
    toggle.type = "button";
    toggle.className = "link replies-toggle";
    toggle.textContent = `Show replies (${comment.replyCount})`;
    const earlier = document.createElement("button");
    earlier.type = "button";
    earlier.className = "link replies-toggle";
    earlier.textContent = "Show earlier replies";
    earlier.hidden = true;
    let offset = 0, first = 0;
    async function loadPage(pageOffset, mode = "append") {
      const page = await api(`/api/thread/${encodeURIComponent(post)}?parentId=${encodeURIComponent(comment.id)}&offset=${pageOffset}`);
      list.hidden = false;
      const items = page.comments.map(renderComment);
      if (mode === "replace") {
        list.replaceChildren(...items);
        first = pageOffset;
      } else if (mode === "prepend") {
        list.prepend(...items);
        first = pageOffset;
      } else list.append(...items);
      earlier.hidden = first === 0;
      if (mode !== "prepend") offset = page.next;
      toggle.hidden = offset === null;
      toggle.textContent = "Show more replies";
      sendSize();
    }
    toggle.addEventListener("click", () => run(toggle, () => loadPage(offset)));
    earlier.addEventListener("click", () => run(earlier, () => loadPage(Math.max(0, first - 50), "prepend")));
    replyLoaders.set(comment.id, loadPage);
    body.append(earlier, toggle, list);
  }

  async function refresh(offset = 0, mode = offset ? "append" : "replace") {
    thread = await api(`/api/thread/${encodeURIComponent(post)}?offset=${offset}`);
    parentOrigin = new URL(thread.url).origin;
    $("earlier").hidden = thread.kind !== "blog";
    $("fediverse-help").textContent = thread.kind === "remote"
      ? "Paste this address into your app to open and reply to the original post. Replies appear here only if they reach Petrio and pass review."
      : "Paste this address into your app's search, open the post, and reply. Replies received by Petrio appear here after review.";
    $("original-post").hidden = !thread.rootText;
    $("original-post-text").textContent = thread.rootText || "";
    if (window.self === window.top) {
      document.body.classList.add("standalone");
      $("standalone").hidden = false;
      $("article-title").textContent = thread.title;
      $("article-link").href = thread.url;
      $("article-link").textContent = thread.kind === "blog" ? "Read the article ↗" : "Open the original page ↗";
      document.title = `${thread.title} · Petrio`;
    }
    $("like").disabled = false;
    $("like").setAttribute("aria-pressed", String(thread.liked));
    $("like-label").textContent = thread.liked ? "Liked" : "Like";
    $("like-count").textContent = thread.likes ? String(thread.likes) : "";
    $("count").textContent = String(thread.total);
    $("count").hidden = !thread.total;
    $("note").value = thread.conversation;
    const list = $("comments");
    if (mode === "replace") replyLoaders.clear();
    const items = thread.comments.map(renderComment);
    if (mode === "replace") {
      list.replaceChildren(...items);
      firstPage = offset;
    } else if (mode === "prepend") {
      list.prepend(...items);
      firstPage = offset;
    } else list.append(...items);
    placeReplyComposer();
    $("earlier-comments").hidden = firstPage === 0;
    $("empty").hidden = list.children.length > 0;
    if (mode !== "prepend") nextPage = thread.next ?? null;
    $("more").hidden = nextPage === null;
    $("skeleton").hidden = true;
    sendSize();
  }

  async function run(button, callback) {
    button.disabled = true;
    try { await callback(); }
    catch (error) { status(error.message, true); }
    finally { button.disabled = false; updateComposer(); sendSize(); }
  }

  async function like() {
    const result = await api(`/api/thread/${encodeURIComponent(post)}/like`, { liked: !thread.liked });
    await refresh();
    if (result.liked) status("Thanks for the like!");
  }

  async function signIn(hint) {
    const response = await api(`/auth/${provider}/start`, { thread: post, hint, standalone: window.self === window.top });
    saveDraft();
    window.top.location.href = response.url;
  }

  field(replyForm, "reply-cancel").addEventListener("click", () => {
    if (posting) return status("Please wait for your comment to finish posting.", true);
    if (field(replyForm, "comment").value.trim() && !confirm("Discard your draft reply?")) return;
    const target = replyForm.parentElement?.querySelector(".reply-action");
    closeSignin();
    field(replyForm, "comment").value = "";
    replyTarget = null;
    requests.set(replyForm, crypto.randomUUID());
    replyForm.remove();
    activeForm = mainForm;
    saveDraft();
    (target || field(mainForm, "comment")).focus();
    sendSize();
  });
  for (const form of [mainForm, replyForm]) {
    const box = field(form, "comment");
    box.addEventListener("input", () => {
      requests.set(form, crypto.randomUUID());
      saveDraft();
      grow(form);
      updateComposer();
    });
    box.addEventListener("focus", () => {
      if (activeForm !== form && !$("signin").hidden) closeSignin();
      activeForm = form;
      saveDraft();
      updateComposer();
    });
    box.addEventListener("blur", () => setTimeout(updateComposer, 150));
    box.addEventListener("keydown", event => {
      if (event.key === "Enter" && (event.ctrlKey || event.metaKey)) form.requestSubmit();
    });
    form.addEventListener("submit", event => {
      event.preventDefault();
      if (posting) return;
      activeForm = form;
      if (!box.value.trim()) return box.focus();
      if (!session.user) return openSignin("Sign in to post");
      run(field(form, "submit"), async () => {
        const parentId = form === replyForm ? replyTarget?.id : null;
        if (form === replyForm && !parentId) throw new Error("The comment you were replying to is unavailable.");
        posting = true;
        box.disabled = true;
        let result;
        try {
          result = await api(`/api/thread/${encodeURIComponent(post)}/comments`, {
            content: box.value, public: true, request: requests.get(form), parentId,
          });
        } finally {
          box.disabled = false;
          posting = false;
        }
        box.value = "";
        requests.set(form, crypto.randomUUID());
        if (form === replyForm) {
          replyTarget = null;
          replyForm.remove();
          activeForm = mainForm;
        }
        saveDraft();
        grow(form);
        await refresh();
        if (parentId && replyLoaders.has(parentId)) await replyLoaders.get(parentId)(0);
        status(session.user.via === "Mastodon" && result.pending
          ? "Posted on Mastodon. It will appear here after review."
          : result.pending ? "Thanks! Your comment will appear once it's reviewed." : "Your comment is live.");
      });
    });
  }

  for (const button of document.querySelectorAll("[data-provider]")) {
    button.addEventListener("click", () => {
      provider = button.dataset.provider;
      for (const other of document.querySelectorAll("[data-provider]")) other.classList.toggle("selected", other === button);
      const needsHandle = provider === "mastodon" || provider === "bluesky";
      $("handle-form").hidden = !needsHandle;
      sendSize();
      if (!needsHandle) return run(button, () => signIn(null));
      $("handle-label").textContent = provider === "mastodon" ? "Your Mastodon server" : "Your Bluesky handle";
      $("handle").placeholder = provider === "mastodon" ? "mastodon.social" : "you.bsky.social";
      $("handle").value = "";
      $("handle").focus();
    });
  }
  const continueWithHandle = () => {
    const value = $("handle").value.trim().replace(/^@/, "");
    if (!value) return $("handle").focus();
    run($("handle-go"), () => signIn(value));
  };
  $("handle-go").addEventListener("click", continueWithHandle);
  $("handle").addEventListener("keydown", event => {
    if (event.key === "Enter") { event.preventDefault(); continueWithHandle(); }
  });
  $("signin-close").addEventListener("click", closeSignin);

  $("like").addEventListener("click", () => {
    if (!session.user) {
      try { sessionStorage.setItem(intentKey, "like"); } catch { /* Ignore unavailable storage. */ }
      return openSignin("Sign in to like");
    }
    run($("like"), like);
  });
  $("more").addEventListener("click", () => run($("more"), () => refresh(nextPage)));
  $("earlier-comments").addEventListener("click", () => run($("earlier-comments"), () => refresh(Math.max(0, firstPage - 50), "prepend")));
  $("logout").addEventListener("click", () => run($("logout"), async () => {
    await api("/api/logout", {});
    session = await api("/api/session");
    renderSession();
    await refresh();
    status("You're signed out.");
  }));
  $("copy").addEventListener("click", () => run($("copy"), async () => {
    try {
      await navigator.clipboard.writeText($("note").value);
      status("Address copied. Paste it into your app's search.");
    } catch {
      $("note").focus();
      $("note").select();
      status("Select the address and copy it.", true);
    }
  }));
  $("earlier").addEventListener("click", () => run($("earlier"), async () => {
    await api(`/api/thread/${encodeURIComponent(post)}/import`, {});
    await refresh();
    status(session.moderated ? "Done. Newly found replies appear after review." : "Replies are up to date.");
  }));
  $("fediverse").addEventListener("toggle", sendSize);

  function sendSize() {
    if (window.parent === window || !parentOrigin) return;
    window.parent.postMessage({
      type: "raccoon-discussion-size", post,
      height: Math.ceil(document.body.getBoundingClientRect().height),
    }, parentOrigin);
  }
  new ResizeObserver(sendSize).observe(document.body);

  async function initialize() {
    if (!/^[a-f0-9]{32}$/.test(post || "")) throw new Error("Open the comments from a blog post.");
    session = await api("/api/session");
    try {
      const draft = JSON.parse(sessionStorage.getItem(draftKey) || "null");
      if (draft?.replyTarget?.id && draft?.replyTarget?.name) {
        replyTarget = draft.replyTarget;
        field(replyForm, "comment").value = draft.replyContent ?? draft.content ?? "";
        if (/^[a-zA-Z0-9-]{16,80}$/.test(draft.replyRequest || draft.request)) requests.set(replyForm, draft.replyRequest || draft.request);
        if (draft.activeReply !== false) activeForm = replyForm;
      }
      field(mainForm, "comment").value = draft?.replyContent === undefined && replyTarget ? "" : draft?.content || "";
      if (/^[a-zA-Z0-9-]{16,80}$/.test(draft?.request) && (!replyTarget || draft.replyContent !== undefined)) requests.set(mainForm, draft.request);
    } catch (error) {
      console.warn("Draft could not be restored:", error.name);
    }
    renderSession();
    renderReplyTarget();
    grow(mainForm);
    grow(replyForm);
    if (requestedComment && /^[a-zA-Z0-9-]{1,80}$/.test(requestedComment)) {
      try {
        const location = await api(`/api/thread/${encodeURIComponent(post)}/comments/${encodeURIComponent(requestedComment)}/location`);
        await refresh(location.offset, "replace");
        if (location.parentId) {
          const loadReplies = replyLoaders.get(location.parentId);
          if (!loadReplies) throw new Error("This comment is unavailable. The conversation may have changed.");
          await loadReplies(location.replyOffset, "replace");
        }
        const target = [...$("comments").querySelectorAll(".comment")]
          .find(item => item.dataset.commentId === requestedComment && !item.querySelector(":scope > .removed-comment"));
        if (!target) throw new Error("This comment is unavailable. The conversation may have changed.");
        target.classList.add("permalink-target");
        target.tabIndex = -1;
        target.focus({ preventScroll: true });
        requestAnimationFrame(() => {
          target.scrollIntoView({ block: "center" });
          if (window.parent !== window && parentOrigin) {
            window.parent.postMessage({
              type: "raccoon-discussion-focus", post, top: target.getBoundingClientRect().top,
            }, parentOrigin);
          }
        });
      } catch (error) {
        await refresh();
        status(error.message, true);
      }
    } else {
      if (replyTarget) {
        try {
          const location = await api(`/api/thread/${encodeURIComponent(post)}/comments/${encodeURIComponent(replyTarget.id)}/location`);
          await refresh(location.offset, "replace");
        } catch (error) {
          await refresh();
          status(`Your reply draft is saved, but its comment could not be located: ${error.message}`, true);
        }
      } else await refresh();
      if (requestedComment) status("This comment link is invalid.", true);
    }
    document.querySelector(".petrio").setAttribute("aria-busy", "false");
    let intent = null;
    try { intent = sessionStorage.getItem(intentKey); sessionStorage.removeItem(intentKey); } catch { /* Ignore. */ }
    if (session.user && intent === "like" && !thread.liked) await run($("like"), like);
    if (session.user && /^comment:[a-zA-Z0-9-]{16,80}$/.test(intent || "")) {
      await run($("like"), async () => {
        await api(`/api/comments/${encodeURIComponent(intent.slice(8))}/like`, { liked: true });
        await refresh();
        status("Thanks for the like!");
      });
    }
    if (session.user && field(activeForm, "comment").value.trim()) {
      if ($("status").hidden || !$("status").classList.contains("error")) {
        status("Welcome back! Your draft is ready to post.");
      }
      field(activeForm, "comment").focus();
    }
  }
  initialize().catch(error => {
    $("skeleton").hidden = true;
    status(`${error.message} Reload the page to try again.`, true);
  });
})();
