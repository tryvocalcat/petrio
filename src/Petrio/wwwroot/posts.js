(function () {
  "use strict";
  const search = document.getElementById("post-search");
  const list = document.getElementById("post-list");
  const status = document.getElementById("post-status");
  const more = document.getElementById("post-more");
  let posts = [], limit = 12;

  function render() {
    const query = search.value.trim().toLocaleLowerCase();
    const matches = posts.filter(post => post.title.toLocaleLowerCase().includes(query));
    list.replaceChildren(...matches.slice(0, limit).map(post => {
      const card = document.createElement("article");
      card.className = "post-card";
      const info = document.createElement("div");
      const heading = document.createElement("h3");
      const article = document.createElement("a");
      article.href = post.url;
      article.textContent = post.title;
      heading.append(article);
      const counts = document.createElement("p");
      counts.textContent = `${post.comments} comments · ${post.likes} likes`;
      info.append(heading, counts);
      const discussion = document.createElement("a");
      discussion.className = "post-discuss";
      discussion.href = `/embed?post=${encodeURIComponent(post.id)}`;
      discussion.textContent = "Join conversation";
      discussion.setAttribute("aria-label", `Join the conversation about ${post.title}`);
      card.append(info, discussion);
      return card;
    }));
    status.textContent = matches.length ? `${matches.length} ${matches.length === 1 ? "post" : "posts"}` : "No posts match your search.";
    more.hidden = limit >= matches.length;
  }

  search.addEventListener("input", () => { limit = 12; render(); });
  more.addEventListener("click", () => { limit += 12; render(); });
  fetch("/api/posts?recentComments=true", { cache: "no-store" })
    .then(response => {
      if (!response.ok) throw new Error("Post list could not be loaded.");
      return response.json();
    })
    .then(result => { posts = result; render(); })
    .catch(error => {
      console.error("Could not load conversations:", error);
      status.textContent = "Conversations are unavailable right now. Please try again later.";
    });
})();
