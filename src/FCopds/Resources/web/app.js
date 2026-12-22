(function () {
  "use strict";

  const state = {
    meta: null,
    user: null,
    sideTab: "authors",
    filterText: "",
    activeQuery: { type: "all", value: "" },
    sort: "title",
    dir: "asc",
    books: [],
    booksTotal: 0,
    booksOffset: 0,
    loadingBooks: false,
    selectedBookId: null,
    includeUploaded: false
  };

  const $ = (id) => document.getElementById(id);
  const esc = (s) => String(s == null ? "" : s).replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", "\"": "&quot;", "'": "&#39;" }[c]));
  const fmtSize = (bytes) => {
    if (!bytes || bytes <= 0) return "";
    if (bytes < 1024) return bytes + " Б";
    if (bytes < 1048576) return (bytes / 1024).toFixed(1).replace(".", ",") + " КБ";
    return (bytes / 1048576).toFixed(1).replace(".", ",") + " МБ";
  };

  async function api(url, opts) {
    const res = await fetch(url, Object.assign({ credentials: "same-origin" }, opts || {}));
    const ct = res.headers.get("content-type") || "";
    const data = ct.includes("application/json") ? await res.json() : await res.text();
    if (!res.ok) throw new Error((data && data.error) || ("HTTP " + res.status));
    return data;
  }

  // --- Client-side E2EE key derivation (PBKDF2 -> AES-256-GCM) ---
  async function deriveAndStoreE2eeKey(password, kdfSaltBase64) {
    if (!window.crypto || !window.crypto.subtle || !password || !kdfSaltBase64) return;
    try {
      const enc = new TextEncoder();
      const salt = Uint8Array.from(atob(kdfSaltBase64), (c) => c.charCodeAt(0));
      const baseKey = await crypto.subtle.importKey("raw", enc.encode(password), "PBKDF2", false, ["deriveKey"]);
      const aesKey = await crypto.subtle.deriveKey(
        { name: "PBKDF2", salt, iterations: 100000, hash: "SHA-256" },
        baseKey,
        { name: "AES-GCM", length: 256 },
        true,
        ["encrypt", "decrypt"]
      );
      const jwk = await crypto.subtle.exportKey("jwk", aesKey);
      sessionStorage.setItem("fatcat_e2ee_jwk", JSON.stringify(jwk));
    } catch (e) {
      console.warn("E2EE key derivation failed:", e);
    }
  }

  function clearE2eeKey() {
    try { sessionStorage.removeItem("fatcat_e2ee_jwk"); } catch {}
  }

  function applyTheme(dark) {
    document.body.classList.toggle("dark", !!dark);
  }

  function updateAuthUi() {
    const logged = !!state.user;
    $("btnAuth").classList.toggle("hidden", logged);
    $("btnLogout").classList.toggle("hidden", !logged);
    $("btnShelf").classList.toggle("hidden", !logged);
    $("btnUpload").classList.toggle("hidden", !logged);
    $("userBadge").classList.toggle("hidden", !logged);
    if (logged) $("userBadge").textContent = state.user.displayName || state.user.email;
    $("shelfControls").classList.toggle("hidden", !logged || !state.selectedBookId || String(state.selectedBookId).startsWith("upload:"));
  }

  function openModal(title, html) {
    $("modalTitle").textContent = title;
    $("modalBody").innerHTML = html;
    $("modalBackdrop").classList.remove("hidden");
  }
  function closeModal() {
    $("modalBackdrop").classList.add("hidden");
    $("modalBody").innerHTML = "";
  }

  async function loadMeta() {
    state.meta = await api("/api/catalog/meta");
    state.user = state.meta.user || null;
    $("libInfo").textContent = state.meta.libraryName + ": " + state.meta.booksCount + " книг";
    const savedTheme = localStorage.getItem("fatcat_theme");
    applyTheme(savedTheme ? savedTheme === "dark" : !!state.meta.darkTheme);
    updateAuthUi();
  }

  const sideListCache = new Map();
  const SIDE_CACHE_TTL_MS = 120000;
  const SIDE_CACHE_MAX = 40;

  async function apiCachedSide(url) {
    const now = Date.now();
    const hit = sideListCache.get(url);
    if (hit && now - hit.ts < SIDE_CACHE_TTL_MS) return hit.data;
    const data = await api(url);
    if (sideListCache.size >= SIDE_CACHE_MAX) {
      const oldestKey = sideListCache.keys().next().value;
      sideListCache.delete(oldestKey);
    }
    sideListCache.set(url, { ts: now, data });
    return data;
  }

  async function loadSideList() {
    const listEl = $("sideList");
    if (state.sideTab === "search") {
      listEl.innerHTML = "";
      return;
    }
    listEl.innerHTML = '<div class="books-status">Загрузка…</div>';
    try {
      const q = encodeURIComponent(state.filterText.trim());
      let data, html = "";
      if (state.sideTab === "authors") {
        data = await apiCachedSide("/api/catalog/authors?filter=" + q + "&limit=300");
        html = data.items.map((a) => `<div class="side-item" data-type="author" data-val="${esc(a.name)}">${esc(a.name)} (${a.count})</div>`).join("");
      } else if (state.sideTab === "sequences") {
        data = await apiCachedSide("/api/catalog/sequences?filter=" + q + "&limit=300");
        html = data.items.map((s) => `<div class="side-item" data-type="sequence" data-val="${esc(s.name)}">${esc(s.name)} (${s.count})</div>`).join("");
      } else if (state.sideTab === "genres") {
        data = await apiCachedSide("/api/catalog/genres?filter=" + q);
        html = data.items.map((g) => `<div class="side-item" data-type="genre" data-val="${esc(g.tag)}">${esc(g.name)} (${g.count})</div>`).join("");
      }
      listEl.innerHTML = html || '<div class="books-status">Ничего не найдено</div>';
      listEl.querySelectorAll(".side-item").forEach((el) => {
        if (state.activeQuery.type === el.dataset.type && state.activeQuery.value === el.dataset.val) {
          el.classList.add("active");
        }
        el.addEventListener("click", () => {
          listEl.querySelectorAll(".side-item.active").forEach((x) => x.classList.remove("active"));
          el.classList.add("active");
          state.activeQuery = { type: el.dataset.type, value: el.dataset.val };
          loadBooks(true);
          $("sidebar").classList.remove("open");
        });
      });
    } catch (e) {
      listEl.innerHTML = '<div class="books-status">' + esc(e.message) + "</div>";
    }
  }

  async function loadBooks(reset) {
    if (state.loadingBooks) return;
    if (reset) {
      state.books = [];
      state.booksOffset = 0;
      state.booksTotal = 0;
      $("booksBody").innerHTML = "";
    }
    if (!reset && state.books.length >= state.booksTotal && state.booksTotal > 0) return;

    state.loadingBooks = true;
    $("booksStatus").textContent = "Загрузка книг…";

    try {
      const p = new URLSearchParams();
      p.set("sort", state.sort);
      p.set("dir", state.dir);
      p.set("offset", String(state.booksOffset));
      p.set("limit", "100");
      if (state.includeUploaded) p.set("includeUploaded", "1");
      if (state.activeQuery.type === "author") p.set("author", state.activeQuery.value);
      else if (state.activeQuery.type === "sequence") p.set("sequence", state.activeQuery.value);
      else if (state.activeQuery.type === "genre") p.set("genre", state.activeQuery.value);
      else if (state.activeQuery.type === "search") p.set("q", state.activeQuery.value);

      const data = state.activeQuery.type === "shelf"
        ? await api("/api/shelf?tag=" + encodeURIComponent(state.activeQuery.value || ""))
        : await api("/api/catalog/books?" + p.toString());

      const items = data.items || [];
      state.booksTotal = data.total || items.length;
      state.booksOffset += items.length;
      appendBookRows(items);
      state.books = state.books.concat(items);

      $("booksStatus").textContent = state.books.length === 0
        ? "Книги не найдены"
        : ("Показано " + state.books.length + " из " + state.booksTotal);

      if (reset && state.books.length > 0 && !state.books[0].isUploadedPending) {
        selectBook(state.books[0].id);
      }
    } catch (e) {
      $("booksStatus").textContent = "Ошибка: " + e.message;
    } finally {
      state.loadingBooks = false;
    }
  }

  function shelfBadges(s) {
    if (!s) return "";
    let out = "";
    if (s.reading) out += "📖";
    if (s.favorite) out += "★";
    if (s.toDownload) out += "⬇";
    return out;
  }

  function appendBookRows(items) {
    const body = $("booksBody");
    const frag = document.createDocumentFragment();
    for (const b of items) {
      const tr = document.createElement("tr");
      tr.dataset.id = b.id;
      if (b.isUploadedPending) tr.classList.add("pending-row");
      const statusBadge = b.isUploadedPending ? (" [" + (b.uploadStatus === "pending" ? "на обработке" : b.uploadStatus) + "]") : "";
      tr.innerHTML =
        `<td class="num">${esc(shelfBadges(b.shelf))}</td>` +
        `<td title="${esc(b.title)}">${esc(b.title)}${esc(statusBadge)}</td>` +
        `<td class="num">${b.seqNum ? esc(b.seqNum) : ""}</td>` +
        `<td class="size">${esc(fmtSize(b.size))}</td>` +
        `<td class="num">${esc(b.added || "")}</td>` +
        `<td title="${esc(b.genre || "")}">${esc(b.genre || "")}</td>`;
      tr.addEventListener("click", () => {
        if (!b.isUploadedPending) selectBook(b.id);
      });
      frag.appendChild(tr);
    }
    body.appendChild(frag);
  }

  async function selectBook(bookId) {
    state.selectedBookId = bookId;
    document.querySelectorAll("#booksBody tr.selected").forEach((r) => r.classList.remove("selected"));
    const row = document.querySelector(`#booksBody tr[data-id="${CSS.escape(bookId)}"]`);
    if (row) row.classList.add("selected");

    try {
      const b = await api("/api/catalog/book/" + encodeURIComponent(bookId));
      $("detailTitle").textContent = b.title || "Без названия";
      const authorsHtml = (b.authors || []).map((a) => `<a data-a="${esc(a)}">${esc(a)}</a>`).join(", ");
      const genresHtml = (b.genres || []).map((g) => `<a data-g="${esc(g.tag)}">${esc(g.name)}</a>`).join(", ");
      const seqHtml = (b.sequences || []).map((s) => `<a data-s="${esc(s.name)}">${esc(s.name)}${s.number ? " (#" + s.number + ")" : ""}</a>`).join(", ");
      $("detailMeta").innerHTML =
        (authorsHtml ? `<div><b>Автор:</b> ${authorsHtml}</div>` : "") +
        (genresHtml ? `<div><b>Жанр:</b> ${genresHtml}</div>` : "") +
        (seqHtml ? `<div><b>Серия:</b> ${seqHtml}</div>` : "");
      $("detailMeta").querySelectorAll("a").forEach((a) => {
        a.addEventListener("click", () => {
          if (a.dataset.a) state.activeQuery = { type: "author", value: a.dataset.a };
          else if (a.dataset.g) state.activeQuery = { type: "genre", value: a.dataset.g };
          else if (a.dataset.s) state.activeQuery = { type: "sequence", value: a.dataset.s };
          loadBooks(true);
        });
      });

      $("detailActions").classList.remove("hidden");
      $("btnRead").href = b.readUrl;
      $("btnDlFb2").classList.toggle("hidden", !b.downloadFb2Url);
      if (b.downloadFb2Url) $("btnDlFb2").href = b.downloadFb2Url;
      $("btnDlEpub").href = b.downloadEpubUrl;
      $("detailAnnotation").textContent = b.annotation || "";
      $("detailCover").src = b.coverUrl || "/book_cover.jpg";
      $("detailCover").onerror = () => { $("detailCover").src = "/book_cover.jpg"; };

      updateShelfButtons(b.shelf);
      updateAuthUi();
    } catch (e) {
      $("detailTitle").textContent = "Ошибка загрузки карточки";
    }
  }

  function updateShelfButtons(shelf) {
    document.querySelectorAll("#shelfControls .btn-tag").forEach((btn) => {
      const tag = btn.dataset.tag;
      btn.classList.toggle("active", !!(shelf && shelf[tag]));
    });
  }

  window.__fatcat = { state, $, esc, api, deriveAndStoreE2eeKey, clearE2eeKey, applyTheme, updateAuthUi, openModal, closeModal, loadSideList, loadBooks, updateShelfButtons, loadMeta };
})();

(function () {
  "use strict";
  const { state, $, esc, api, deriveAndStoreE2eeKey, clearE2eeKey, applyTheme, updateAuthUi, openModal, closeModal, loadSideList, loadBooks, updateShelfButtons, loadMeta } = window.__fatcat;

  function showAuthModal(mode, resetToken) {
    if (mode === "register") {
      openModal("Регистрация", `
        <form id="authForm">
          <div class="form-row"><label>Имя (только для отображения)</label><input name="displayName" required maxlength="64"></div>
          <div class="form-row"><label>Email</label><input name="email" type="email" required></div>
          <div class="form-row"><label>Пароль (минимум 8 символов)</label><input name="password" type="password" minlength="8" required></div>
          <div id="authMsg" class="form-msg"></div>
          <div class="detail-actions">
            <button type="submit" class="btn-primary">Зарегистрироваться</button>
            <button type="button" id="toLogin" class="btn-secondary">Уже есть аккаунт</button>
          </div>
        </form>`);
      $("toLogin").onclick = () => showAuthModal("login");
      $("authForm").onsubmit = async (e) => {
        e.preventDefault();
        const f = e.target;
        try {
          const r = await api("/api/auth/register", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ displayName: f.displayName.value, email: f.email.value, password: f.password.value })
          });
          state.user = r.user;
          await deriveAndStoreE2eeKey(f.password.value, r.user.kdfSalt);
          updateAuthUi();
          closeModal();
          if (r.verificationEmailSent) alert("Регистрация завершена! Проверьте почту для подтверждения email.");
        } catch (err) { $("authMsg").textContent = err.message; }
      };
      return;
    }

    if (mode === "forgot") {
      openModal("Восстановление пароля", `
        <form id="authForm">
          <div class="form-row"><label>Email аккаунта</label><input name="email" type="email" required></div>
          <div class="form-msg">Внимание: при сбросе пароля ранее зашифрованный прогресс чтения и закладки будут очищены.</div>
          <div id="authMsg" class="form-msg"></div>
          <div class="detail-actions">
            <button type="submit" class="btn-primary">Отправить ссылку</button>
            <button type="button" id="toLogin" class="btn-secondary">Назад</button>
          </div>
        </form>`);
      $("toLogin").onclick = () => showAuthModal("login");
      $("authForm").onsubmit = async (e) => {
        e.preventDefault();
        try {
          await api("/api/auth/forgot", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ email: e.target.email.value })
          });
          $("authMsg").className = "form-msg ok";
          $("authMsg").textContent = "Если аккаунт существует, ссылка отправлена на указанный email.";
        } catch (err) { $("authMsg").textContent = err.message; }
      };
      return;
    }

    if (mode === "reset") {
      openModal("Новый пароль", `
        <form id="authForm">
          <div class="form-row"><label>Новый пароль (минимум 8 символов)</label><input name="password" type="password" minlength="8" required></div>
          <div class="form-msg">Старый зашифрованный прогресс и закладки будут сброшены.</div>
          <div id="authMsg" class="form-msg"></div>
          <button type="submit" class="btn-primary">Сохранить пароль</button>
        </form>`);
      $("authForm").onsubmit = async (e) => {
        e.preventDefault();
        try {
          await api("/api/auth/reset", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ token: resetToken, password: e.target.password.value })
          });
          showAuthModal("login");
        } catch (err) { $("authMsg").textContent = err.message; }
      };
      return;
    }

    openModal("Авторизация", `
      <form id="authForm">
        <div class="form-row"><label>Email</label><input name="email" type="email" required></div>
        <div class="form-row"><label>Пароль</label><input name="password" type="password" required></div>
        <div id="authMsg" class="form-msg"></div>
        <div class="detail-actions">
          <button type="submit" class="btn-primary">Войти</button>
          <button type="button" id="toReg" class="btn-secondary">Регистрация</button>
          <button type="button" id="toForgot" class="btn-secondary">Забыли пароль?</button>
        </div>
      </form>`);
    $("toReg").onclick = () => showAuthModal("register");
    $("toForgot").onclick = () => showAuthModal("forgot");
    $("authForm").onsubmit = async (e) => {
      e.preventDefault();
      const f = e.target;
      try {
        const r = await api("/api/auth/login", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ email: f.email.value, password: f.password.value })
        });
        state.user = r.user;
        await deriveAndStoreE2eeKey(f.password.value, r.user.kdfSalt);
        updateAuthUi();
        closeModal();
        loadBooks(true);
      } catch (err) { $("authMsg").textContent = err.message; }
    };
  }

  function showShelfModal() {
    openModal("Книжная полка", `
      <div class="shelf-tabs">
        <button type="button" class="btn-secondary" data-st="">Все на полке</button>
        <button type="button" class="btn-secondary" data-st="reading">Читаю</button>
        <button type="button" class="btn-secondary" data-st="favorite">Избранное</button>
        <button type="button" class="btn-secondary" data-st="download">На скачивание</button>
        <button type="button" class="btn-secondary" data-st="uploads">Мои загрузки</button>
      </div>
      <div id="shelfHint" class="books-status">Выберите фильтр — список откроется в главной таблице книг.</div>`);
    $("modalBody").querySelectorAll("[data-st]").forEach((btn) => {
      btn.onclick = () => {
        state.activeQuery = { type: "shelf", value: btn.dataset.st };
        closeModal();
        loadBooks(true);
      };
    });
  }

  function showUploadModal() {
    const maxMb = state.meta ? state.meta.maxUploadSizeMb : 50;
    openModal("Добавить книгу", `
      <form id="uploadForm">
        <p>Файлы <b>.fb2</b> и <b>.fb2.zip</b> добавляются и становятся доступны сразу. Остальные форматы (EPUB, PDF, DJVU, MOBI, DOCX, RTF, TXT и др.) помещаются в очередь на обработку администратором (конвертация / OCR) и видны только вам.</p>
        <div class="form-row"><label>Файл книги (до ${maxMb} МБ)</label><input type="file" name="file" required></div>
        <div id="uploadMsg" class="form-msg"></div>
        <button type="submit" class="btn-primary">Загрузить</button>
      </form>`);
    $("uploadForm").onsubmit = async (e) => {
      e.preventDefault();
      const file = e.target.file.files[0];
      if (!file) return;
      const fd = new FormData();
      fd.append("file", file);
      $("uploadMsg").className = "form-msg";
      $("uploadMsg").textContent = "Загрузка…";
      try {
        const r = await api("/api/books/upload", { method: "POST", body: fd });
        $("uploadMsg").className = "form-msg ok";
        $("uploadMsg").textContent = r.message || "Готово!";
        loadBooks(true);
      } catch (err) {
        $("uploadMsg").className = "form-msg";
        $("uploadMsg").textContent = err.message;
      }
    };
  }

  async function showHelpModal() {
    try {
      const h = await api("/api/help");
      const creditsHtml = (h.credits || []).map((c) =>
        `<div class="credit-item"><b>${esc(c.name)}</b> — ${esc(c.author)}<br><small>${esc(c.role)} · <a href="${esc(c.url)}" target="_blank" rel="noopener">${esc(c.url)}</a></small></div>`
      ).join("");
      const rules = h.customRulesHtml || `
        <ul>
          <li>Чтение и скачивание книг доступны всем посетителям библиотеки.</li>
          <li>Регистрация (email + пароль) открывает личную полку, метки («Читаю», «Избранное», «На скачивание»), закладки в читалке и загрузку книг.</li>
          <li>Прогресс чтения и закладки шифруются в браузере вашим паролем (AES-256-GCM). На сервере хранится только хэш пароля.</li>
          <li>Загруженные FB2 доступны сразу; иные форматы проходят обработку администратором.</li>
          <li>После 100 неудачных попыток входа за час IP-адрес временно блокируется.</li>
        </ul>`;
      openModal("Справка и О программе", `
        <div style="display:flex;align-items:center;gap:14px;margin-bottom:10px">
          <img src="/web/fatcat_logo_square.png" alt="FatCatOPDS" style="width:72px;height:72px">
          <div>
            <h3 style="margin:0">${esc(h.appName)} v. ${esc(h.version)}</h3>
            <div>Автор: <b>${esc(h.author)}</b></div>
            <div>${esc(h.copyright)}</div>
          </div>
        </div>
        <h4>Правила использования сайта</h4>
        ${rules}
        <h4>О программе и благодарности</h4>
        <p>Проект создан на основе <b>TinyOPDS</b> (<a href="https://github.com/sensboston/tinyopds" target="_blank" rel="noopener">sensboston/tinyopds</a>, SeNSSoFT, лицензия MIT).</p>
        ${creditsHtml}`);
    } catch (e) {
      openModal("Справка", "<p>Ошибка загрузки справки: " + esc(e.message) + "</p>");
    }
  }

  function wireEvents() {
    $("modalClose").onclick = closeModal;
    $("modalBackdrop").onclick = (e) => { if (e.target === $("modalBackdrop")) closeModal(); };
    $("btnAuth").onclick = () => showAuthModal("login");
    $("btnLogout").onclick = async () => {
      try { await api("/api/auth/logout", { method: "POST" }); } catch {}
      state.user = null;
      clearE2eeKey();
      updateAuthUi();
      loadBooks(true);
    };
    $("btnShelf").onclick = showShelfModal;
    $("btnUpload").onclick = showUploadModal;
    $("btnHelp").onclick = showHelpModal;
    $("btnTheme").onclick = () => {
      const dark = !document.body.classList.contains("dark");
      applyTheme(dark);
      localStorage.setItem("fatcat_theme", dark ? "dark" : "light");
    };
    $("btnMenuToggle").onclick = () => $("sidebar").classList.toggle("open");

    document.querySelectorAll(".side-tab").forEach((btn) => {
      btn.onclick = () => {
        document.querySelectorAll(".side-tab").forEach((x) => x.classList.remove("active"));
        btn.classList.add("active");
        state.sideTab = btn.dataset.tab;
        const isSearch = state.sideTab === "search";
        $("filterBox").classList.toggle("hidden", isSearch);
        $("searchBox").classList.toggle("hidden", !isSearch);
        if (!isSearch) loadSideList();
        else $("sideList").innerHTML = "";
      };
    });

    let filterTimer = null;
    $("sideFilter").oninput = () => {
      clearTimeout(filterTimer);
      filterTimer = setTimeout(() => { state.filterText = $("sideFilter").value; loadSideList(); }, 180);
    };
    const runSearch = () => {
      state.activeQuery = { type: "search", value: $("searchInput").value.trim() };
      state.includeUploaded = $("chkShowUploaded").checked;
      loadBooks(true);
    };
    $("btnSearchGo").onclick = runSearch;
    $("searchInput").onkeydown = (e) => { if (e.key === "Enter") runSearch(); };
    $("chkShowUploaded").onchange = runSearch;

    document.querySelectorAll(".books-table th.sortable").forEach((th) => {
      th.onclick = () => {
        const s = th.dataset.sort;
        if (state.sort === s) state.dir = state.dir === "asc" ? "desc" : "asc";
        else { state.sort = s; state.dir = "asc"; }
        loadBooks(true);
      };
    });

    $("booksScroll").addEventListener("scroll", () => {
      const el = $("booksScroll");
      if (el.scrollTop + el.clientHeight >= el.scrollHeight - 160) loadBooks(false);
    });

    document.querySelectorAll("#shelfControls .btn-tag").forEach((btn) => {
      btn.onclick = async () => {
        if (!state.user || !state.selectedBookId) return;
        const tag = btn.dataset.tag;
        const next = !btn.classList.contains("active");
        const payload = { bookId: state.selectedBookId };
        payload[tag] = next;
        try {
          const r = await api("/api/shelf/toggle", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify(payload)
          });
          updateShelfButtons(r);
          const row = document.querySelector(`#booksBody tr[data-id="${CSS.escape(state.selectedBookId)}"] td.num`);
          if (row) row.textContent = (r.reading ? "📖" : "") + (r.favorite ? "★" : "") + (r.toDownload ? "⬇" : "");
        } catch (e) { alert(e.message); }
      };
    });

    let dragging = false;
    $("splitter").addEventListener("mousedown", () => { dragging = true; });
    window.addEventListener("mousemove", (e) => {
      if (!dragging) return;
      const w = Math.max(190, Math.min(480, e.clientX));
      $("sidebar").style.width = w + "px";
    });
    window.addEventListener("mouseup", () => { dragging = false; });
  }

  async function init() {
    wireEvents();
    try { await loadMeta(); } catch (e) { console.error(e); }
    await Promise.all([loadSideList(), loadBooks(true)]);

    const params = new URLSearchParams(location.search);
    if (params.get("reset")) showAuthModal("reset", params.get("reset"));
  }

  init();
})();
