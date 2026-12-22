/*
 * Chat UI for the Aigent Studio tool window. It renders the selected chat and the settings form, and talks to
 * the extension only through WebView2 messages. Credentials and network requests stay in the extension; key
 * fields send a new key to the extension but never receive one.
 */
(() => {
  'use strict';
  const { markdownElement, fileTextElement, safeLinkUrl } = window.AigentMarkdown;

  // ----- Host bridge: WebView2 messages, with per-window UI state in localStorage. -----
  const webview = window.chrome?.webview;
  const host = {
    postMessage: message => webview ? webview.postMessage(message) : console.log('[no host]', message),
    getState: () => { try { return JSON.parse(localStorage.getItem('aigent-ui') || 'null'); } catch { return null; } },
    setState: value => { try { localStorage.setItem('aigent-ui', JSON.stringify(value)); return true; } catch { return false; } }
  };
  const $ = id => document.getElementById(id);
  const post = (type, fields = {}) => host.postMessage({ type, ...fields });
  const postChat = (type, fields = {}) => post(type, { sessionId: state?.session.id, ...fields });

  // ----- UI state -----
  const saved = host.getState() || {};
  const drafts = new Map(Object.entries(saved.drafts || {})), deletedChats = new Set();
  const detailOpen = new Map(), turnNodes = new Map(), collapsedOnComplete = new Set(), liveTimers = new Map();
  let historyExpanded = saved.historyExpanded !== false, chatExpanded = saved.chatExpanded !== false;
  let chatScrollTop = 0, chatFollowBottom = true, confirmingDelete;
  const effortLabels = { off: 'Provider default', none: 'None', minimal: 'Minimal', low: 'Low', medium: 'Medium', high: 'High', xhigh: 'Extra high', max: 'Maximum' };
  let state, page = 'chat', submitting = false, selectionPending = false, timer, noticeSource, approvalCards = [], attachments = [];
  let settingsDirty = false, settingsRevision = 0, settingsSaving = false, queuedSettings;
  let profileDrafts = [], editingProfileId;

  // The draft's tool selection (undefined means all tools) and the open tool picker, if any. The last selection
  // chosen or sent carries over to chats without a draft of their own, such as new chats.
  let selectedTools, toolPicker, lastTools = saved.lastTools;

  // The open add menu, if any, and the settings that save on their own, even while chats run.
  let attachMenu;
  const DISPLAY_PREFERENCES = ['expandDetails', 'collapseDetailsOnComplete', 'showOtherWorkspaceChats'];

  /** An empty draft for a chat that has none yet: no text or images, and the last tool selection. */
  function newDraft() { return { text: '', images: [], ...(lastTools === undefined ? {} : { enabledTools: [...lastTools] }) }; }

  function el(tag, cls, text) {
    const node = document.createElement(tag);
    if (cls) node.className = cls;
    if (text !== undefined) node.textContent = text;
    return node;
  }

  /** Shows a banner and records its source, so a resolved settings error can dismiss it. */
  function notice(text, error = false, source) {
    noticeSource = source;
    $('notice').hidden = false;
    $('notice').classList.toggle('error', error);
    $('noticeText').textContent = text;
  }

  /** Applies VS theme colors (CSS variables) and the light, dark, or high-contrast mode. */
  function applyTheme(message) {
    const root = document.documentElement;
    for (const [name, value] of Object.entries(message.vars || {})) root.style.setProperty(name, value);
    root.dataset.theme = message.highContrast ? 'high-contrast' : message.dark ? 'dark' : 'light';
    root.style.colorScheme = message.dark ? 'dark' : 'light';
  }

  // ----- Pages and drafts -----

  /**
   * Shows the chat page (history plus the selected chat) or the settings page; leaving settings saves the form.
   * expandChat reopens a collapsed conversation, as selecting or creating a chat does.
   */
  function setPage(next, expandChat = false) {
    if (page === 'settings' && next !== 'settings') {
      saveSettingsForm();
      if (!$('settingsError').hidden) notice($('settingsError').textContent, true, 'settings');
    }
    page = next;
    $('settings').hidden = next !== 'settings';
    $('history').hidden = next !== 'chat';
    $('chatPaneHeader').hidden = next !== 'chat';
    setChatExpanded(expandChat || chatExpanded);
    if (expandChat) saveDraft();

    if (next === 'settings' && state && !settingsDirty) populateSettings(state.settings);
    if (next === 'chat') {
      if (historyExpanded) renderHistory();
      $(chatExpanded ? 'prompt' : 'toggleChat').focus();
    }
  }

  /**
   * Remembers the composer text, images, and tool selection of the selected chat, plus the pane layout. Each chat
   * keeps its own draft; drafts live in localStorage, so they survive the UI being recreated. Deleted chats keep no
   * draft. When the images do not fit in localStorage, the stored copy drops them, and images stay for this session.
   */
  function saveDraft() {
    const sessionId = state?.session.id ?? saved.sessionId;
    if (sessionId && !deletedChats.has(sessionId)) {
      drafts.set(sessionId, { text: $('prompt').value, images: attachments, ...(selectedTools === undefined ? {} : { enabledTools: [...selectedTools] }) });
    }
    const layout = { sessionId, historyExpanded, chatExpanded, ...(lastTools === undefined ? {} : { lastTools }) };
    if (host.setState({ drafts: Object.fromEntries(drafts), ...layout })) return;
    const withoutImages = Object.fromEntries([...drafts].map(([id, draft]) => [id, { ...draft, images: [] }]));
    host.setState({ drafts: withoutImages, ...layout });
  }

  /** Shows or hides the conversation and composer, keeping the draft and the reading position. */
  function setChatExpanded(expanded) {
    const reopening = !chatExpanded && expanded;
    if (chatExpanded && !expanded) { chatScrollTop = $('chat').scrollTop; chatFollowBottom = nearBottom(); }

    // The header stays visible; hidden panes keep their scroll position.
    chatExpanded = expanded;
    $('toggleChat').setAttribute('aria-expanded', String(expanded));
    $('chat').hidden = page !== 'chat' || !expanded;
    $('composerArea').hidden = page !== 'chat' || !expanded;
    $('app').classList.toggle('chat-collapsed', page === 'chat' && !expanded);
    if (reopening && page === 'chat') {
      $('chat').scrollTop = chatScrollTop;
      if (chatFollowBottom) scrollBottom();
    }
  }

  /** Shows or hides the history list without changing the selected chat, its draft, or the reading position. */
  function setHistoryExpanded(expanded) {
    const follow = page === 'chat' && nearBottom();
    historyExpanded = expanded;
    $('toggleHistory').setAttribute('aria-expanded', String(expanded));
    $('historyContent').hidden = !expanded;
    if (expanded) renderHistory();
    if (follow) scrollBottom();
  }

  function restoreDraft(sessionId) {
    const draft = drafts.get(sessionId) ?? newDraft();
    $('prompt').value = draft.text || '';
    attachments = draft.images || [];
    selectedTools = draft.enabledTools;
    renderAttachments();
    renderToolsButton();
  }

  // ----- Images and references in the composer -----

  /** Shows images as thumbnails; data URLs only, as the page loads nothing remote. */
  function gallery(images) {
    const container = el('div', 'image-gallery');
    for (const image of images || []) {
      const img = el('img'); img.src = image.dataUrl; img.alt = image.name; img.title = image.name;
      container.append(img);
    }
    return container;
  }

  /** Shows the draft's images above the message box, each with a remove button. */
  function renderAttachments() {
    $('attachments').replaceChildren(...attachments.map((image, index) => {
      const container = el('div', 'attachment'), img = el('img'), remove = el('button', '', '×');
      img.src = image.dataUrl; img.alt = image.name; img.title = image.name;
      remove.type = 'button'; remove.title = `Remove ${image.name}`; remove.setAttribute('aria-label', remove.title);
      remove.disabled = !!(state?.running || submitting);
      remove.addEventListener('click', () => { attachments.splice(index, 1); renderAttachments(); saveDraft(); });
      container.append(img, remove);
      return container;
    }));
  }

  /**
   * Adds image files to the draft: PNG, JPEG, WebP, or GIF; at most 10 per message, 20 MB each, 50 MB in total.
   * Errors show as a notice. The host checks the images again when the message is sent.
   */
  async function addImages(files) {
    if (state?.running || submitting) return;
    const sessionId = state?.session.id;
    try {
      // Check the count, types, and sizes before reading anything.
      const selected = Array.from(files);
      if (!selected.length) return;
      if (attachments.length + selected.length > 10) throw new Error('Attach up to 10 images per message.');
      if (selected.some(file => !['image/png', 'image/jpeg', 'image/webp', 'image/gif'].includes(file.type))) throw new Error('Use PNG, JPEG, WebP, or GIF images.');
      if (selected.some(file => file.size > 20 * 1024 * 1024)) throw new Error('Each image must be 20 MB or smaller.');

      // Read them as data URLs, then check the total size.
      const added = await Promise.all(selected.map(file => new Promise((resolve, reject) => {
        const reader = new FileReader();
        reader.onerror = () => reject(new Error(`Could not read ${file.name || 'the image'}.`));
        reader.onload = () => resolve({ id: crypto.randomUUID(), name: file.name || 'Pasted image', dataUrl: reader.result });
        reader.readAsDataURL(file);
      })));
      if ([...attachments, ...added].reduce((size, image) => size + image.dataUrl.length * .75, 0) > 50 * 1024 * 1024) throw new Error('Images must be 50 MB or smaller in total.');

      // The chat may have changed or started a turn while the files were read.
      if (state?.session.id !== sessionId || state?.running || submitting) return;
      attachments.push(...added);
      renderAttachments(); saveDraft();
    } catch (error) { notice(error.message, true); }
  }

  /** Inserts text at the composer's cursor, separated from neighboring text by spaces. */
  function insertIntoPrompt(text) {
    const prompt = $('prompt'), start = prompt.selectionStart ?? prompt.value.length, end = prompt.selectionEnd ?? start;
    const before = prompt.value.slice(0, start), after = prompt.value.slice(end);
    const insert = (before && !/\s$/.test(before) ? ' ' : '') + text + (/^\s/.test(after) ? '' : ' ');
    prompt.value = before + insert + after;
    prompt.selectionStart = prompt.selectionEnd = before.length + insert.length;
    prompt.focus();
    saveDraft();
  }

  /** Shows the add menu's file item as loading, available with the file's name, or unavailable with a reason. */
  function renderReferenceItem(reference) {
    const item = $('referenceFile'), detail = reference?.name || reference?.unavailable;
    item.replaceChildren('Reference active file');
    item.disabled = !reference?.text;
    item.title = reference?.text ? `Insert ${reference.text}` : reference?.unavailable || '';
    if (detail) item.append(el('span', 'hint', ` · ${detail}`));
  }

  /** Opens the add menu above its button and asks the host which file is active. */
  function openAttachMenu() {
    if ($('attachButton').disabled) return;
    attachMenu = { requestId: crypto.randomUUID() };
    renderReferenceItem(undefined);
    postChat('activeFileRequest', { requestId: attachMenu.requestId });

    // Anchor the menu's bottom-left corner just above the button.
    $('attachMenu').hidden = false;
    const area = $('composerArea').getBoundingClientRect(), button = $('attachButton').getBoundingClientRect();
    $('attachMenu').style.left = `${button.left - area.left}px`;
    $('attachMenu').style.bottom = `${area.bottom - button.top + 4}px`;
    $('attachButton').setAttribute('aria-expanded', 'true');
    $('attachImage').focus();
  }

  /** Hides the add menu and optionally returns keyboard focus to its button. */
  function closeAttachMenu(restoreFocus = true) {
    if (!attachMenu) return;
    attachMenu = undefined;
    $('attachMenu').hidden = true;
    $('attachButton').setAttribute('aria-expanded', 'false');
    if (restoreFocus) $('attachButton').focus();
  }

  // ----- Message rendering -----

  function formatJson(value) { try { return JSON.stringify(JSON.parse(value), null, 2); } catch { return value || ''; } }

  /** Returns a one-line preview of a tool call's first argument, or '' when there is none. */
  function firstArgumentPreview(argumentsJson) {
    let args;
    try { args = JSON.parse(argumentsJson); } catch { return ''; }
    if (!args || typeof args !== 'object') return '';
    const value = Object.values(args)[0];
    if (value === undefined) return '';
    return (typeof value === 'string' ? value : JSON.stringify(value)).replace(/\s+/g, ' ').trim();
  }

  /** Labels a reasoning or tool part with its status and elapsed time. */
  function timingLabel(part, now = Date.now()) {
    if (part.status === 'awaiting_approval') return `awaiting approval for ${Math.floor(((part.waitingMs || 0) + Math.max(0, now - (part.waitingStartedAt ?? now))) / 1000)}s`;
    const duration = part.startedAt === undefined ? '' : `${Math.floor(Math.max(0, (part.endedAt ?? now) - part.startedAt) / 1000)}s`;
    if (part.kind === 'reasoning') {
      const label = part.reasoningSource === 'summary' ? 'Thinking summary' : 'Thinking';
      return duration ? `${label} for ${duration}` : label;
    }
    if (part.status === 'running') return duration || '0s';
    return duration ? `${part.status} in ${duration}` : part.status;
  }

  /**
   * Describes what a running turn waits on: the model before its first output, then an estimate of streamed
   * tokens (about four characters each), naming the tool whose call is being written.
   */
  function activityLabel(activity, now = Date.now()) {
    const seconds = `${Math.floor(Math.max(0, now - activity.startedAt) / 1000)}s`;
    const tokens = chars => `~${formatTokens(Math.ceil(chars / 4))} tokens`;
    if (activity.kind === 'review') {
      return activity.respondingAt === undefined ? `Waiting for reviewer of ${activity.toolName} for ${seconds}`
        : `Reviewer assessing ${activity.toolName} · ${tokens(activity.outputChars)} · ${seconds}`;
    }
    if (activity.respondingAt === undefined) return `Waiting for response for ${seconds}`;
    if (activity.toolKey !== undefined) return `Writing ${activity.toolName || 'tool'} call · ${tokens(activity.toolChars)} · ${seconds}`;
    return `Model responding · ${tokens(activity.outputChars)} · ${seconds}`;
  }

  // Live labels tick while a turn runs.
  function updateTimers() {
    for (const [node, label] of liveTimers) {
      if (!node.isConnected) liveTimers.delete(node);
      else node.textContent = label();
    }
    if (!liveTimers.size && timer !== undefined) { clearInterval(timer); timer = undefined; }
  }
  function syncTimers() {
    updateTimers();
    if (liveTimers.size && timer === undefined) timer = setInterval(updateTimers, 250);
  }
  function timedLabel(node, part, turn) {
    node.textContent = timingLabel(part, turn.status === 'running' ? Date.now() : part.endedAt ?? part.startedAt);
    const live = turn.status === 'running' && ((part.startedAt !== undefined && part.endedAt === undefined
      && (part.kind === 'reasoning' || part.status === 'running')) || part.status === 'awaiting_approval');
    if (live) liveTimers.set(node, () => timingLabel(part));
  }

  /** Renders a turn's assistant parts, keeping manually opened or closed details across streamed updates. */
  function renderParts(turn, container) {
    container.querySelectorAll('details').forEach(node => detailOpen.set(node.dataset.key, node.open));
    container.replaceChildren();
    for (const part of turn.parts) {
      if (part.kind === 'text') { container.append(markdownElement(part.text)); continue; }
      if (part.kind === 'error') { container.append(el('div', 'error', part.text)); continue; }

      // Reasoning and tool calls are disclosures; finished ones collapse once if the setting asks for it.
      const details = el('details', 'part-details'), key = `${turn.id}:${part.id}`, summary = el('summary'), body = el('div', 'detail-body');
      const complete = turn.status !== 'running' || (part.kind === 'reasoning' ? part.endedAt !== undefined : !['queued', 'awaiting_approval', 'running'].includes(part.status));
      if (!state.settings.collapseDetailsOnComplete || !complete) collapsedOnComplete.delete(key);
      else if (!collapsedOnComplete.has(key)) { detailOpen.set(key, false); collapsedOnComplete.add(key); }
      details.dataset.key = key;
      details.open = detailOpen.has(key) ? detailOpen.get(key) : !!state.settings.expandDetails;

      if (part.kind === 'reasoning') {
        details.classList.add('reasoning');
        const label = el('span', 'reasoning-label'); timedLabel(label, part, turn);
        summary.append(label); body.append(markdownElement(part.text));
      } else {
        const name = el('span', 'tool-name', part.name);
        name.title = part.name;
        summary.append(name);
        const preview = firstArgumentPreview(part.arguments);
        if (preview) { const argument = el('span', 'tool-argument', preview); argument.title = preview; summary.append(argument); }
        const status = el('span', 'tool-status'); timedLabel(status, part, turn);
        summary.append(status);
        body.append(el('div', 'label', 'Arguments'), el('pre', '', formatJson(part.arguments)));
        if (part.permission) body.append(el('div', 'label', `Authorization: ${part.permission.method}`));
        if (part.permission?.review) body.append(reviewInfo(part.permission.review));
        if (part.result !== undefined) body.append(el('div', 'label', 'Result'), fileTextElement(formatJson(part.result), 'pre'));
        if (part.images?.length) body.append(gallery(part.images));
      }

      const chevron = el('span', 'detail-chevron'); chevron.setAttribute('aria-hidden', 'true');
      summary.append(chevron);
      details.append(summary, body); container.append(details);
    }

    // A running turn shows what it is waiting on, with a ticking timer.
    if (turn.status !== 'running') return;
    const thinking = el('div', 'thinking', turn.parts.length ? 'Agent working' : 'Waiting for model');
    if (turn.activity) {
      const activity = turn.activity, label = () => activityLabel(activity);
      thinking.textContent = label();
      liveTimers.set(thinking, label);
    }
    container.append(thinking);
  }

  function messageTime(value) {
    const node = el('time', 'message-time'), date = new Date(value);
    if (!Number.isNaN(date.getTime())) {
      node.dateTime = date.toISOString();
      node.textContent = date.toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });
      node.title = date.toLocaleString();
    }
    return node;
  }

  /** Footer of an assistant reply: time plus the profile, model, and effort the turn used. */
  function assistantFooter(turn) {
    const footer = document.createDocumentFragment();
    footer.append(messageTime(turn.assistantCreatedAt ?? turn.createdAt));
    if (turn.modelConfig) footer.append(el('span', 'turn-model', `${turn.modelConfig.profileName} · ${turn.modelConfig.model} · ${effortLabel(turn.modelConfig.reasoningEffort)}`));
    return footer;
  }

  function renderTurn(turn) {
    const section = el('section', 'turn'), userGroup = el('div', 'user-message-group'), user = el('div', 'user-message'), userFooter = el('div', 'message-footer');
    section.dataset.turnId = turn.id;
    user.setAttribute('aria-label', 'User message');
    if (turn.text) user.append(fileTextElement(turn.text, 'div', 'message-text'));
    if (turn.images?.length) user.append(gallery(turn.images));
    // The turn's tool selection opens the picker: editable while the turn runs, read-only afterwards.
    const tools = el('button', 'quiet turn-tools-button', toolSelectionLabel(turn.enabledTools));
    tools.type = 'button'; tools.title = 'Tools for this turn';
    tools.setAttribute('aria-controls', 'toolPicker'); tools.setAttribute('aria-expanded', 'false');
    tools.addEventListener('click', () => openToolPicker(turn.id, tools));
    if (toolPicker?.turnId === turn.id) { tools.setAttribute('aria-expanded', 'true'); toolPicker.opener = tools; }

    // Fork & edit starts a new chat with the history before this message and puts the message in its draft.
    const fork = el('button', 'quiet fork-button', 'Fork & edit');
    fork.type = 'button'; fork.disabled = !!state?.running;
    fork.title = 'Create a new chat with history before this message, then edit and resend it.';
    fork.addEventListener('click', () => postChat('fork', { turnId: turn.id }));
    userFooter.append(fork, tools, messageTime(turn.createdAt));
    userGroup.append(user, userFooter);

    const assistant = el('div', 'assistant-message'), footer = el('div', 'message-footer'), parts = el('div', 'assistant-parts');
    assistant.setAttribute('aria-label', 'Assistant message');
    renderParts(turn, parts);
    footer.append(assistantFooter(turn));
    assistant.append(parts, footer);
    section.append(userGroup, assistant);
    turnNodes.set(turn.id, { parts, footer, tools });
    return section;
  }

  function nearBottom() { const chat = $('chat'); return chat.scrollHeight - chat.scrollTop - chat.clientHeight < 100; }
  function scrollBottom() { if (page === 'chat') $('chat').scrollTop = $('chat').scrollHeight; }

  /** Shows the chat's saved project guidance above its turns. */
  function renderWorkspaceInstructions() {
    const instructions = state.session.workspaceInstructions;
    if (!instructions) return;
    const details = el('details', 'workspace-instructions'), body = el('div', 'detail-body');
    details.dataset.key = `${state.session.id}:workspace-instructions`;
    details.open = detailOpen.get(details.dataset.key) ?? false;
    body.append(el('div', 'hint', instructions.path), el('pre', '', instructions.text));
    details.append(el('summary', '', 'Workspace instructions (agents.md)'), body);
    $('messages').append(details);
  }

  function renderSession(forceBottom = false) {
    const follow = forceBottom || nearBottom();
    $('messages').querySelectorAll('details').forEach(node => detailOpen.set(node.dataset.key, node.open));
    $('chatTitle').textContent = state.session.title; $('chatTitle').title = state.session.title;
    const profile = activeProfile();
    $('modelLabel').textContent = `${profile.model} · ${profile.apiMode === 'responses' ? 'Responses' : 'Chat Completions'}${state.session.forkedFrom ? ' · Forked chat' : ''}`;
    renderModelSelectors();
    $('messages').replaceChildren(); turnNodes.clear();
    renderWorkspaceInstructions();
    state.session.turns.forEach(turn => $('messages').append(renderTurn(turn)));
    syncTimers();
    $('emptyState').hidden = !!state.session.turns.length;
    renderUsage(); renderRunning();
    if (follow) scrollBottom();
  }

  /** Abbreviates token counts with k and M. */
  function formatTokens(value) {
    if (value < 1000) return String(value);
    const kilo = Number((value / 1000).toFixed(1));
    return kilo < 1000 ? `${kilo}k` : `${Number((value / 1000000).toFixed(1))}M`;
  }

  /** Context shows the latest input count (and share of the maximum, if set); usage shows chat totals. */
  function renderUsage() {
    const latest = [...state.session.turns].reverse().find(turn => turn.lastUsage)?.lastUsage;
    const context = $('contextUsage'), maximum = activeProfile().maxContextTokens;
    context.textContent = latest ? `Context: ${formatTokens(latest.input)}` : 'Context: —';
    context.title = latest
      ? `Last reported request input: ${latest.input.toLocaleString()} tokens, including cached input, history, instructions, and tools. New messages and tool results are counted after the next API report.`
      : 'No input token count reported by the API yet.';
    if (latest && maximum > 0) {
      context.textContent += `/${formatTokens(maximum)} (${Math.round(latest.input / maximum * 100)}%)`;
      context.title += ` Configured maximum: ${maximum.toLocaleString()} tokens. Output and reasoning also need space in the context window.`;
    }
    const usage = state.session.usage;
    if (!usage?.total) { $('usage').textContent = 'No token usage reported yet'; $('usage').title = ''; return; }
    $('usage').textContent = `Usage: ${formatTokens(usage.total)} tokens · ${formatTokens(usage.cached)} cached`;
    $('usage').title = `Cumulative API usage: ${usage.total.toLocaleString()} tokens (${usage.input.toLocaleString()} input · ${usage.output.toLocaleString()} output${usage.reasoning == null ? '' : ` · ${usage.reasoning.toLocaleString()} reasoning`}) · ${usage.cached.toLocaleString()} cached. Updated after each model request. Cached tokens are included in input.`;
  }

  /** Lists the chat's changed files with net line counts; clicking a row asks the host for a diff by file ID. */
  function renderFileChanges() {
    const files = state?.fileChanges || [];
    $('fileChanges').hidden = !files.length;
    $('fileChangesTitle').textContent = `Changed files (${files.length})`;

    const rows = files.map(file => {
      const row = el('button', 'file-change');
      row.type = 'button';
      row.title = `${file.path} — Open diff against chat original`;
      const name = file.path.split('/').pop();
      row.append(el('span', 'file-change-name', name));

      // The parent path tells files with the same name apart.
      const parent = file.path.slice(0, file.path.length - name.length).replace(/\/$/, '');
      if (parent) row.append(el('span', 'file-change-path', parent));

      // Binary files get a label instead of line counts.
      const counts = el('span', 'file-change-counts');
      if (file.binary) counts.append(el('span', 'muted', 'Binary'));
      else counts.append(el('span', 'lines-added', `+${file.added}`), el('span', 'lines-removed', `-${file.removed}`));
      row.append(counts);
      row.addEventListener('click', () => postChat('openFileDiff', { id: file.id }));
      return row;
    });
    $('fileChangesList').replaceChildren(...rows);
  }

  /** Enables or disables controls for running turns, pending submissions, and settings saves. */
  function renderRunning() {
    const busy = state?.running || submitting || settingsSaving || selectionPending;
    const anyRunning = state?.anyRunning ?? state?.running;
    $('sendButton').hidden = !!state?.running; $('stopButton').hidden = !state?.running;
    $('sendButton').disabled = busy; $('prompt').disabled = !!(state?.running || submitting);
    $('attachButton').disabled = !!(state?.running || submitting);
    if ($('attachButton').disabled) closeAttachMenu(false);
    $('toolsButton').disabled = !!(state?.running || submitting);
    $('attachments').querySelectorAll('button').forEach(button => { button.disabled = !!(state?.running || submitting); });
    for (const id of ['modelSelector', 'effortSelector']) $(id).disabled = busy;
    document.querySelectorAll('.fork-button').forEach(button => { button.disabled = busy; });
    for (const id of ['newButton', 'renameButton', 'closeChat']) $(id).disabled = submitting || settingsSaving;
    document.querySelectorAll('#settingsForm input, #settingsForm select, #settingsForm textarea, #settingsForm button').forEach(field => {
      // Display preferences stay editable because they never affect running requests.
      field.disabled = !DISPLAY_PREFERENCES.includes(field.name) && (anyRunning || submitting);
    });
    $('removeProfile').disabled = anyRunning || submitting || settingsSaving || profileDrafts.length < 2;

    // History rows refresh as submissions and saves start or finish.
    document.querySelectorAll('#history .session-row button').forEach(button => { button.disabled = submitting || settingsSaving; });
    renderChatActivity();
  }

  // ----- History -----

  /** Returns how many approval cards wait in a chat. The cards come from the host for every chat. */
  function waitingCards(sessionId) { return approvalCards.filter(card => card.chatId === sessionId).length; }

  /** A history label: the title, then Needs approval or Running, then Unread. */
  function chatLabel(session) {
    const status = waitingCards(session.id) ? 'Needs approval' : session.running ? 'Running' : '';
    return [session.title, status, session.unread ? 'Unread' : ''].filter(Boolean).join(' · ');
  }

  /** Keeps the selected chat's status in its header, so a collapsed conversation still shows pending decisions. */
  function renderChatActivity() {
    const waiting = waitingCards(state?.session.id);
    $('chatPaneActivity').textContent = waiting ? `${waiting} awaiting approval` : state?.running ? 'Running' : '';
    $('chatPaneActivity').hidden = !waiting && !state?.running;
  }

  /** Keeps background counts in the history header, which stays visible while the list is collapsed. */
  function renderHistoryActivity() {
    const sessions = state?.sessions || [];
    const running = sessions.filter(session => session.running).length;
    const waiting = sessions.filter(session => waitingCards(session.id)).length;
    $('historyActivity').textContent = [running ? `${running} running` : '', waiting ? `${waiting} awaiting approval` : ''].filter(Boolean).join(' · ');
    $('historyActivity').hidden = !running && !waiting;
  }

  /**
   * Lists the chats whose title matches the search: running chats first with live activity and elapsed time, then
   * the others with a delete button that asks for confirmation in the row. Keeps the list's scroll and focus.
   */
  function renderHistory() {
    renderHistoryActivity();
    if (!state || !historyExpanded || page !== 'chat') return;
    const scrollTop = $('historyContent').scrollTop, focused = document.activeElement;
    const focusedSession = focused?.closest?.('#history .session-row')?.dataset.sessionId, focusedAction = focused?.dataset.sessionAction;
    const query = $('historySearch').value.toLowerCase();
    const sessions = (state.sessions || []).filter(session => session.title.toLowerCase().includes(query));
    const disabled = submitting || settingsSaving;

    $('sessionList').replaceChildren(); $('runningSessionList').replaceChildren();
    $('runningChats').hidden = !sessions.some(session => session.running);
    if (!sessions.some(session => !session.running)) $('sessionList').append(el('p', 'muted', 'No saved chats found.'));

    for (const session of sessions) {
      // Every row opens its chat; the selected chat is marked.
      const row = el('div', `session-row${session.id === state.session.id ? ' active' : ''}`), open = el('button');
      row.dataset.sessionId = session.id;
      open.type = 'button'; open.dataset.sessionAction = 'open'; open.disabled = disabled;
      if (session.id === state.session.id) open.setAttribute('aria-current', 'true');
      open.append(el('span', 'session-title', chatLabel(session)));
      open.title = session.title;
      open.addEventListener('click', () => { confirmingDelete = undefined; saveDraft(); post('openSession', { id: session.id }); setPage('chat', true); });
      row.append(open);

      // Running chats show what they are doing and for how long; they cannot be deleted.
      if (session.running) {
        const preview = el('span', 'session-activity', session.activityText || 'Waiting for model');
        preview.title = preview.textContent;
        open.append(preview);
        const elapsed = el('span', 'session-elapsed muted');
        elapsed.title = 'Time on the current response or tool stage';
        timedLabel(elapsed, { kind: 'tool', status: 'running', startedAt: session.stepStartedAt ?? Date.parse(session.updatedAt) }, { status: 'running' });
        row.append(elapsed);
        $('runningSessionList').append(row);
        continue;
      }

      // Deleting takes a second click on the row's own confirmation.
      if (confirmingDelete === session.id) {
        const yes = el('button', 'secondary', 'Delete'), no = el('button', 'quiet', 'Cancel');
        yes.type = no.type = 'button'; yes.disabled = no.disabled = disabled;
        yes.dataset.sessionAction = 'delete'; no.dataset.sessionAction = 'open';
        yes.addEventListener('click', () => { confirmingDelete = undefined; post('deleteSession', { id: session.id }); });
        no.addEventListener('click', () => { confirmingDelete = undefined; renderHistory(); });
        row.append(el('span', 'session-confirm', 'Delete?'), yes, no);
      } else {
        const remove = el('button', 'quiet', '×');
        remove.type = 'button'; remove.dataset.sessionAction = 'delete'; remove.disabled = disabled;
        remove.title = 'Delete chat'; remove.setAttribute('aria-label', `Delete ${session.title}`);
        remove.addEventListener('click', () => { confirmingDelete = session.id; renderHistory(); });
        row.append(remove);
      }
      $('sessionList').append(row);
    }

    // Activity updates replace the rows, so focus returns to the same action when it still exists.
    if (focusedSession) {
      const row = Array.from($('history').querySelectorAll('.session-row')).find(item => item.dataset.sessionId === focusedSession);
      (row?.querySelector(`[data-session-action="${focusedAction === 'delete' ? 'delete' : 'open'}"]`) || $('historySearch')).focus({ preventScroll: true });
    }
    $('historyContent').scrollTop = scrollTop;
    syncTimers();
  }

  /** Swaps the chat title for an input; Enter or leaving the field saves, Escape cancels. */
  function startRename() {
    if (!state) return;
    const input = $('renameInput');
    input.value = state.session.title;
    input.hidden = false; $('toggleChat').hidden = true; $('renameButton').hidden = true;
    input.focus(); input.select();
  }
  function finishRename(save) {
    const input = $('renameInput');
    if (input.hidden) return;
    input.hidden = true; $('toggleChat').hidden = false; $('renameButton').hidden = false;
    const title = input.value.trim();
    if (save && title && title !== state?.session.title) postChat('renameSession', { title });
  }

  // ----- Tool picker -----

  function toolSelectionLabel(selection) {
    return selection === undefined || selection === null ? 'Tools: All' : selection.length ? `Tools: ${selection.length}` : 'Tools: Off';
  }

  /**
   * Shows the draft's tool selection on the composer button. The caption stays "Tools"; the tooltip names the
   * selection, and data-state marks a restricted one.
   */
  function renderToolsButton() {
    const button = $('toolsButton');
    button.title = `Tools for your next message: ${toolSelectionLabel(selectedTools).replace('Tools: ', '')}`;
    button.dataset.state = selectedTools === undefined || selectedTools === null ? 'all' : selectedTools.length ? 'some' : 'off';
  }

  /** Hides the tool picker and returns focus to the button that opened it. */
  function closeToolPicker() {
    if (!toolPicker) return;
    const opener = toolPicker.opener;
    toolPicker = undefined;
    $('toolPicker').hidden = true;
    document.querySelectorAll('[aria-controls="toolPicker"]').forEach(button => button.setAttribute('aria-expanded', 'false'));
    if (opener?.isConnected) opener.focus();
  }

  /**
   * Opens the tool picker for the draft (no turn ID) or for a sent turn. The draft offers the tools a new turn
   * would get; a turn shows the catalog it recorded when it was sent.
   */
  function openToolPicker(turnId, opener) {
    closeToolPicker();
    toolPicker = { sessionId: state.session.id, turnId, opener };
    $('toolPicker').hidden = false;
    opener.setAttribute('aria-expanded', 'true');
    renderToolPicker();
    $('closeToolPicker').focus();
  }

  function pickerTurn() { return toolPicker?.turnId ? state.session.turns.find(turn => turn.id === toolPicker.turnId) : undefined; }

  /** The selection the picker shows: the turn's, or the draft's. */
  function pickerSelection() { return toolPicker.turnId ? pickerTurn()?.enabledTools ?? undefined : selectedTools; }

  /** The tools the picker lists: the turn's recorded catalog, or the current catalog for the draft. */
  function pickerCatalog() { return toolPicker.turnId ? pickerTurn()?.availableTools || [] : state.toolCatalog || []; }

  /**
   * Applies a selection (undefined for all tools). For the draft it is saved with the draft; for a running turn the
   * host applies it at once, which cancels pending approvals and running calls of tools switched off.
   */
  function selectTools(selection) {
    if (!toolPicker) return;
    const turn = pickerTurn();
    if (toolPicker.turnId) {
      if (turn?.status !== 'running') return;
      turn.enabledTools = selection;
      postChat('turnTools', { turnId: turn.id, enabledTools: selection });
      const button = turnNodes.get(turn.id)?.tools;
      if (button) button.textContent = toolSelectionLabel(selection);
    } else {
      selectedTools = lastTools = selection;
      renderToolsButton();
      saveDraft();
    }
    renderToolPicker();
  }

  /** Lists the tools as grouped checkboxes. Selected tools that are no longer available stay listed, disabled. */
  function renderToolPicker() {
    if (!toolPicker) return;
    const turn = pickerTurn(), readOnly = !!toolPicker.turnId && turn?.status !== 'running';
    const selection = pickerSelection(), catalog = [...pickerCatalog()];
    $('toolPickerTitle').textContent = toolPicker.turnId ? 'Tools for this turn' : 'Tools for your next message';
    $('toolPickerHint').textContent = readOnly ? 'The selection this turn was sent with. Use Fork & edit to change tools and resend.'
      : toolPicker.turnId ? 'Changes apply to the next model request. Switching a tool off cancels its pending approval or running call.'
      : 'Choose the tools for your next message. Tool permissions still apply.';
    $('enableAllTools').disabled = $('disableAllTools').disabled = readOnly;

    // The draft can list MCP tools by starting the servers; Stop discovery ends that early.
    $('discoverTools').hidden = !!toolPicker.turnId || !state.mcpAvailable;
    $('discoverTools').textContent = state.discovering ? 'Stop discovery' : 'Discover MCP tools';

    for (const name of selection || []) {
      if (!catalog.some(tool => tool.name === name)) catalog.push({ name, label: name, group: 'Unavailable tools', description: 'Not currently available.' });
    }

    // One fieldset per group; focus stays on the same checkbox across re-renders.
    const container = $('toolPickerList'), focused = container.contains(document.activeElement) ? document.activeElement.value : undefined;
    container.replaceChildren();
    if (!catalog.length) container.append(el('p', 'hint', turn && !turn.availableTools ? 'This turn has no recorded tool list.' : 'No tools are available. Open a solution or folder and check the tool settings.'));
    const groups = new Map();
    for (const tool of catalog) {
      let group = groups.get(tool.group);
      if (!group) { group = el('fieldset', 'tool-picker-group'); group.append(el('legend', '', tool.group)); groups.set(tool.group, group); container.append(group); }
      const label = el('label', 'tool-picker-option'), checkbox = el('input');
      checkbox.type = 'checkbox'; checkbox.value = tool.name;
      checkbox.checked = !selection || selection.includes(tool.name);
      checkbox.disabled = readOnly || tool.group === 'Unavailable tools';
      label.title = tool.description || '';
      checkbox.addEventListener('change', () => {
        const next = new Set(pickerSelection() ?? pickerCatalog().map(item => item.name));
        if (checkbox.checked) next.add(tool.name); else next.delete(tool.name);
        selectTools([...next]);
      });
      label.append(checkbox, el('span', '', tool.label));
      group.append(label);
      if (focused === tool.name) checkbox.focus();
    }
  }

  // ----- Approvals -----

  /** Shows an Auto reviewer result: the risk and why, or why no assessment is available. */
  function reviewInfo(review) {
    const node = el('div', 'review-assessment');
    if (review.assessment) node.append(el('p', '', `Reviewer risk: ${review.assessment.risk}`), el('p', 'hint', `Why: ${review.assessment.explanation}`));
    else node.append(el('p', '', 'Reviewer risk: unavailable · Manual approval required'), el('p', 'hint', review.error || 'Reviewer unavailable.'));
    return node;
  }

  /**
   * Renders the selected chat's pending approval cards. Buttons send only host-generated card IDs and decisions;
   * all card text is set with textContent. Arguments show redacted by default, with the full values on request.
   */
  function renderApprovals() {
    const container = $('approvals');
    const previousIds = new Set(Array.from(container.children, node => node.dataset.approvalId));
    const cards = approvalCards.filter(card => card.chatId === state?.session.id);
    container.replaceChildren();

    for (const card of cards) {
      const node = el('section', 'approval-card');
      node.dataset.approvalId = card.id;
      const server = card.kind === 'server';
      node.append(el('strong', '', card.kind === 'repeat' ? 'Repeated tool call' : server ? 'Accept MCP server startup' : 'Tool approval'),
        el('div', 'approval-tool', server ? `MCP server: ${card.serverId}` : `${card.serverId}/${card.toolName}`),
        el('pre', '', JSON.stringify(card.redactedArguments ?? card.arguments, null, 2)),
        el('p', 'hint', card.scope));
      if (card.review) node.append(reviewInfo(card.review));
      // Host-owned execution context: the confined workspace for file tools, the shell for Bash.
      const context = card.source?.context;
      if (context?.workspaceFolder) node.append(el('p', 'hint', `Workspace: ${context.workspaceFolder}`));
      if (context?.shellPath) {
        node.append(el('p', 'hint', `Shell: ${context.shellPath} · Directory: ${context.currentDirectory || context.initialDirectory}`
          + (context.startupRequired ? ' · Starts a new shell, which runs your Bash login profile' : ' · Persistent shell state applies')));
      }

      // Full arguments and the policy trace are available on demand. A server card holds no secret values.
      if (!server) {
        const inspect = el('details');
        inspect.append(el('summary', '', 'Complete arguments and policy trace (may contain secrets)'),
          el('pre', '', JSON.stringify(card.arguments, null, 2)));
        if (card.trace) inspect.append(el('pre', 'hint', JSON.stringify(card.trace, null, 2)));
        node.append(inspect);
      }

      // One decision per card; the buttons disable at once so a double click cannot send two.
      const choices = card.kind === 'tool'
        ? [['once', 'Allow once', 'primary'], ['chat', 'Allow matching calls for this chat', 'secondary'], ['reject', 'Reject', 'secondary']]
        : server ? [['once', 'Accept and start', 'primary'], ['reject', 'Reject', 'secondary']]
        : [['continue', 'Continue once', 'primary'], ['stop', 'Stop turn', 'secondary']];
      const actions = el('div', 'approval-actions');
      for (const [decision, label, style] of choices) {
        const button = el('button', style, label);
        button.type = 'button';
        button.addEventListener('click', () => {
          actions.querySelectorAll('button').forEach(item => { item.disabled = true; });
          postChat('approvalReply', { id: card.id, decision });
        });
        actions.append(button);
      }
      node.append(actions);
      container.append(node);
    }

    // Reveal new decisions.
    if (page === 'chat' && cards.some(card => !previousIds.has(card.id))) scrollBottom();
  }

  /** Shows each MCP server's status from the selected chat's latest turn or tool discovery. */
  function renderServerStatus() {
    const container = $('serverStatus');
    container.replaceChildren();
    Object.entries(state?.serverStatus || {}).forEach(([id, status]) => container.append(el('div', '', `MCP ${id}: ${status}`)));
    container.hidden = !container.childElementCount;
  }

  /** Shows the selected chat's approval mode; Auto and ALWAYS are highlighted on the control. */
  function renderPermissionMode() {
    const select = $('chatPermissionMode');
    select.value = state?.permissionMode || 'normal';
    $('permissionControl').dataset.mode = select.value;
    $('permissionControl').title = `Approval mode for this chat: ${select.options[select.selectedIndex]?.dataset.label}`;
  }

  // ----- Model selection -----

  function profiles() { return state.settings.modelProfiles; }

  /** The profile of the selected chat. */
  function activeProfile() {
    return profiles().find(profile => profile.id === state.activeProfileId) || profiles().find(profile => profile.id === state.settings.defaultProfileId) || profiles()[0];
  }

  /** Replaces a select's options using text nodes, so names cannot inject markup. */
  function selectOptions(select, options, value) {
    select.replaceChildren(...options.map(([id, label]) => { const option = el('option', '', label); option.value = id; return option; }));
    select.value = value;
  }

  function effortLabel(effort) { return effortLabels[effort] || effort; }

  /** Offers the profiles, and the active profile's declared efforts plus the provider default. */
  function renderModelSelectors() {
    const profile = activeProfile();
    selectOptions($('modelSelector'), profiles().map(p => [p.id, p.name]), profile.id);
    selectOptions($('effortSelector'), ['off', ...profile.supportedReasoningEfforts].map(value => [value, effortLabel(value)]), state.activeEffort ?? profile.reasoningEffort);

    // Captions show the current choices; tooltips name what each choice controls.
    const effort = effortLabel($('effortSelector').value);
    $('modelCaption').textContent = profile.name;
    $('effortCaption').textContent = effort;
    $('modelSelector').title = `Model profile for this chat: ${profile.name}`;
    $('effortSelector').title = `Reasoning effort for this chat: ${effort}`;
    $('effortControl').hidden = !profile.supportedReasoningEfforts.length;
  }

  // ----- Settings form -----

  /** Keeps the profile editor and default-profile lists in step with edited names. */
  function renderProfileLists(defaultId = $('defaultProfileId').value) {
    const choices = profileDrafts.map(profile => [profile.id, profile.name]);
    selectOptions($('profileEditor'), choices, editingProfileId);
    selectOptions($('defaultProfileId'), choices, defaultId || state.settings.defaultProfileId || profileDrafts[0].id);
  }

  /** Shows one profile's fields without discarding edits to other profiles. */
  function populateProfile() {
    const profile = profileDrafts.find(p => p.id === editingProfileId), form = $('settingsForm');
    for (const key of ['endpointUrl', 'apiMode', 'model', 'credentialId', 'maxContextTokens', 'temperature', 'reasoningSummary']) {
      const field = form.elements.namedItem(key);
      if (field.type === 'checkbox') field.checked = profile[key]; else field.value = profile[key] ?? '';
    }
    form.elements.namedItem('profileName').value = profile.name;
    $('supportedReasoningEfforts').value = profile.supportedReasoningEfforts.join(', ');
    syncDefaultEffort(profile.reasoningEffort);
    renderKeyStatus();
  }

  /** Parses the supported-efforts field into unique names; throws for invalid names or the reserved "off". */
  function supportedEfforts() {
    const names = $('supportedReasoningEfforts').value.split(',').map(effort => effort.trim()).filter(Boolean);
    const invalid = names.find(effort => effort === 'off' || !/^[A-Za-z0-9][A-Za-z0-9_.-]{0,39}$/.test(effort));
    if (invalid !== undefined) throw new Error(`Invalid reasoning effort "${invalid}". Use up to 40 letters, numbers, dots, underscores, or hyphens; off is reserved.`);
    return [...new Set(names)];
  }

  /** Limits the default effort to the entered efforts (ignoring the list while it is invalid). */
  function syncDefaultEffort(value = $('settingsForm').elements.namedItem('reasoningEffort').value) {
    let supported;
    try { supported = supportedEfforts(); } catch { return; }
    selectOptions($('settingsForm').elements.namedItem('reasoningEffort'), ['off', ...supported].map(effort => [effort, effortLabel(effort)]),
      value === 'off' || supported.includes(value) ? value : 'off');
  }

  /** Reports whether a key is saved for the edited profile's saved endpoint. */
  function renderKeyStatus() {
    const profile = profileDrafts.find(p => p.id === editingProfileId);
    const configured = profiles().find(p => p.id === profile?.id);
    const unsaved = !configured || profile.endpointUrl !== configured.endpointUrl || profile.credentialId !== configured.credentialId;
    const savedKey = !unsaved && state.profileKeys?.[profile.id];
    $('keyStatus').textContent = unsaved ? 'Save the profile before setting its key.' : savedKey ? 'API key saved securely for this endpoint' : 'No API key saved for this endpoint';
    $('removeKey').hidden = !savedKey;
    $('reviewerKeyStatus').textContent = state.reviewerApiKeySet ? 'Reviewer key saved securely' : 'No separate reviewer key';
    $('removeReviewerKey').hidden = !state.reviewerApiKeySet;
  }

  function populateSettings(settings) {
    $('extensionVersion').textContent = `Aigent Studio version ${state.version} · ${state.settingsPath}`;
    const form = $('settingsForm');
    for (const [key, value] of Object.entries(settings)) {
      const field = form.elements.namedItem(key);
      if (!field) continue;
      if (field.type === 'checkbox') field.checked = value;
      else field.value = key === 'mcpServers' ? JSON.stringify({ mcpServers: value }, null, 2) : key === 'permission' ? JSON.stringify(value, null, 2) : value ?? '';
    }
    profileDrafts = structuredClone(settings.modelProfiles);
    if (!profileDrafts.some(p => p.id === editingProfileId)) editingProfileId = activeProfile().id;
    renderProfileLists(settings.defaultProfileId);
    populateProfile();
  }

  /** Sends the next queued save once the previous one has been answered. */
  function flushSettings() {
    if (settingsSaving || !queuedSettings) return;
    settingsSaving = true;
    const fields = queuedSettings; queuedSettings = undefined;
    renderRunning(); post('saveSettings', fields);
  }

  /** Validates the form locally, then queues a save of the complete settings. Errors show under the form. */
  function saveSettingsForm() {
    if (!state || (state.anyRunning ?? state.running) || submitting) return;
    settingsDirty = true;
    const revision = ++settingsRevision;
    queuedSettings = undefined;
    const form = $('settingsForm');
    const invalid = Array.from(form.elements).find(field => field.name && field.validity && !field.validity.valid);
    if (invalid) { $('settingsError').hidden = false; $('settingsError').textContent = `Settings not saved: ${invalid.name}: ${invalid.validationMessage}`; return; }

    try {
      // Start from the current settings so values without a form field are kept.
      const values = new FormData(form), settings = structuredClone(state.settings);
      const number = name => Number(values.get(name)), optional = name => values.get(name) === '' ? null : Number(values.get(name));
      const profile = profileDrafts.find(p => p.id === editingProfileId);
      Object.assign(profile, {
        name: values.get('profileName'), credentialId: values.get('credentialId'), endpointUrl: values.get('endpointUrl'),
        apiMode: values.get('apiMode'), model: values.get('model'), maxContextTokens: optional('maxContextTokens'),
        temperature: optional('temperature'), reasoningEffort: values.get('reasoningEffort'),
        reasoningSummary: form.elements.namedItem('reasoningSummary').checked, supportedReasoningEfforts: supportedEfforts()
      });
      settings.modelProfiles = structuredClone(profileDrafts);
      settings.defaultProfileId = values.get('defaultProfileId');
      renderProfileLists(settings.defaultProfileId);

      // Shared options.
      for (const key of ['expandDetails', 'collapseDetailsOnComplete', 'showOtherWorkspaceChats']) settings[key] = form.elements.namedItem(key).checked;
      for (const key of ['maxIterations', 'requestTimeoutSeconds', 'maxToolResultChars', 'reviewerTimeoutSeconds']) settings[key] = number(key);
      for (const key of ['systemPrompt', 'permissionMode', 'reviewerModel', 'reviewerEndpointUrl', 'reviewerApiMode', 'reviewerReasoningEffort', 'reviewerPromptRisk', 'bashPath']) settings[key] = values.get(key);
      settings.bashEnabled = form.elements.namedItem('bashEnabled').checked;
      settings.permission = JSON.parse(values.get('permission'));
      const mcp = JSON.parse(values.get('mcpServers') || '{"mcpServers":{}}');
      if (!mcp || typeof mcp !== 'object' || Array.isArray(mcp) || Object.keys(mcp).length !== 1 || !mcp.mcpServers || typeof mcp.mcpServers !== 'object' || Array.isArray(mcp.mcpServers)) {
        throw new Error('Use an object with mcpServers keyed by server name.');
      }
      settings.mcpServers = mcp.mcpServers;

      $('settingsError').hidden = true;
      queuedSettings = { settings, revision };
      flushSettings();
    } catch (error) {
      $('settingsError').hidden = false;
      $('settingsError').textContent = `Settings not saved: ${error.message}`;
    }
  }

  /** Sends a key for the edited profile (or the reviewer); an empty value removes it. The field is cleared at once. */
  function saveKey(reviewer, remove = false) {
    const field = $(reviewer ? 'reviewerKey' : 'apiKey'), value = remove ? '' : field.value.trim();
    field.value = '';
    if (!remove && !value) { notice('Enter a key to save, or use Remove.', true); return; }
    if (!reviewer && (settingsDirty || settingsSaving)) { notice('Save valid profile settings before setting its API key.', true); return; }
    if (reviewer) post('setReviewerApiKey', { value });
    else post('setApiKey', { profileId: editingProfileId, value });
  }

  /** Saves or removes a named MCP secret. The value field is cleared at once and the value never comes back. */
  function saveMcpSecret(remove = false) {
    const name = $('mcpSecretName').value.trim(), value = remove ? '' : $('mcpSecretValue').value.trim();
    $('mcpSecretValue').value = '';
    if (!name) { notice('Enter the secret name.', true); return; }
    if (!remove && !value) { notice('Enter a value to save, or use Remove.', true); return; }
    post('setMcpSecret', { name, value });
  }

  // ----- Events -----

  $('composer').addEventListener('submit', event => {
    event.preventDefault();
    if (state?.running || submitting || settingsSaving || selectionPending || (!$('prompt').value.trim() && !attachments.length)) return;
    submitting = true; lastTools = selectedTools; closeToolPicker(); renderRunning();
    postChat('send', { text: $('prompt').value, images: attachments, ...(selectedTools === undefined ? {} : { enabledTools: selectedTools }) });
  });

  // The draft's tool picker toggles from its button; the picker closes with Escape.
  $('toolsButton').addEventListener('click', event => toolPicker && !toolPicker.turnId ? closeToolPicker() : openToolPicker(undefined, event.currentTarget));
  $('closeToolPicker').addEventListener('click', closeToolPicker);
  $('enableAllTools').addEventListener('click', () => selectTools(undefined));
  $('disableAllTools').addEventListener('click', () => selectTools([]));
  $('discoverTools').addEventListener('click', () => postChat(state.discovering ? 'stop' : 'discoverTools'));
  $('toolPicker').addEventListener('keydown', event => { if (event.key === 'Escape') closeToolPicker(); });

  // Images come from the button, the clipboard, or a drop on the composer.
  $('prompt').addEventListener('paste', event => {
    const files = Array.from(event.clipboardData?.files || []);
    if (files.length) { event.preventDefault(); void addImages(files); }
  });
  $('composer').addEventListener('dragover', event => event.preventDefault());
  $('composer').addEventListener('drop', event => { event.preventDefault(); void addImages(event.dataTransfer.files); });
  // The add menu chooses between attaching images and referencing the active editor file.
  $('attachButton').addEventListener('click', () => attachMenu ? closeAttachMenu() : openAttachMenu());
  $('attachImage').addEventListener('click', () => { closeAttachMenu(false); $('imageFiles').click(); });
  $('referenceFile').addEventListener('click', () => {
    const text = attachMenu?.reference?.text;
    closeAttachMenu(false);
    if (text && !$('prompt').disabled) insertIntoPrompt(text);
  });

  // Arrow keys move between enabled items; Escape, Tab, and clicks elsewhere leave the menu.
  $('attachMenu').addEventListener('keydown', event => {
    const items = Array.from($('attachMenu').querySelectorAll('button:not(:disabled)'));
    const index = items.indexOf(document.activeElement);
    if (event.key === 'Escape') { event.preventDefault(); closeAttachMenu(); }
    else if (event.key === 'Tab') closeAttachMenu(false);
    else if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      event.preventDefault();
      items[(index + (event.key === 'ArrowDown' ? 1 : -1) + items.length) % items.length]?.focus();
    }
  });
  document.addEventListener('mousedown', event => {
    if (attachMenu && !$('attachMenu').contains(event.target) && !$('attachButton').contains(event.target)) closeAttachMenu(false);
  });
  $('imageFiles').addEventListener('change', event => { void addImages(event.target.files); event.target.value = ''; });
  $('prompt').addEventListener('keydown', event => {
    if (event.key === 'Enter' && !event.shiftKey && !event.isComposing) { event.preventDefault(); $('composer').requestSubmit(); }
  });
  $('prompt').addEventListener('input', saveDraft);
  $('stopButton').addEventListener('click', () => postChat('stop'));
  $('resetTerminalButton').addEventListener('click', () => postChat('resetTerminal'));
  $('newButton').addEventListener('click', () => { setPage('chat', true); post('newChat'); });

  // History and chat panes collapse independently; their state is remembered with the drafts.
  $('toggleHistory').addEventListener('click', () => { setHistoryExpanded(!historyExpanded); saveDraft(); });
  $('toggleChat').addEventListener('click', () => { setChatExpanded(!chatExpanded); saveDraft(); });
  $('historySearch').addEventListener('input', renderHistory);
  $('renameButton').addEventListener('click', startRename);
  $('renameInput').addEventListener('keydown', event => {
    if (event.key === 'Enter') { event.preventDefault(); finishRename(true); }
    if (event.key === 'Escape') { event.preventDefault(); finishRename(false); }
  });
  $('renameInput').addEventListener('blur', () => finishRename(true));
  $('closeChat').addEventListener('click', () => postChat('closeChat'));
  $('settingsButton').addEventListener('click', () => setPage(page === 'settings' ? 'chat' : 'settings'));
  $('configureButton').addEventListener('click', () => setPage('settings'));
  $('closeSettings').addEventListener('click', () => setPage('chat'));
  $('openSettingsFile').addEventListener('click', () => post('openSettingsFile'));
  $('dismissNotice').addEventListener('click', () => { $('notice').hidden = true; });
  $('saveKey').addEventListener('click', () => saveKey(false));
  $('removeKey').addEventListener('click', () => saveKey(false, true));
  $('saveReviewerKey').addEventListener('click', () => saveKey(true));
  $('removeReviewerKey').addEventListener('click', () => saveKey(true, true));
  $('saveMcpSecret').addEventListener('click', () => saveMcpSecret());
  $('removeMcpSecret').addEventListener('click', () => saveMcpSecret(true));
  $('apiKey').addEventListener('keydown', event => { if (event.key === 'Enter') { event.preventDefault(); saveKey(false); } });
  $('reviewerKey').addEventListener('keydown', event => { if (event.key === 'Enter') { event.preventDefault(); saveKey(true); } });

  // File links open in the editor; other links open outside the IDE. The host checks both again.
  $('messages').addEventListener('click', event => {
    const file = event.target.closest?.('a.file-link');
    if (file) {
      event.preventDefault();
      const number = name => file.dataset[name] === undefined ? undefined : Number(file.dataset[name]);
      post('openFile', { path: file.dataset.filePath, line: number('fileLine'), endLine: number('fileEndLine'), column: number('fileColumn') });
      return;
    }

    const link = event.target.closest?.('a');
    if (!link) return;
    event.preventDefault();
    const url = safeLinkUrl(link.getAttribute('href'));
    if (url) post('openLink', { url });
  });

  // Display preferences save on their own, so a run or an invalid edit elsewhere in the form cannot block them.
  for (const name of DISPLAY_PREFERENCES) {
    const field = $('settingsForm').elements.namedItem(name);
    const savePreference = event => {
      event.stopPropagation();
      if (event.type === 'change' && state) post('displayPreferences', { preferences: { [name]: field.checked } });
    };
    field.addEventListener('input', savePreference);
    field.addEventListener('change', savePreference);
  }

  // Settings: key fields are not settings, so they do not trigger saves.
  const isKeyField = event => event.target.id === 'apiKey' || event.target.id === 'reviewerKey';
  $('settingsForm').addEventListener('input', event => { if (!isKeyField(event)) saveSettingsForm(); });
  $('settingsForm').addEventListener('change', event => { if (!isKeyField(event)) saveSettingsForm(); });
  $('settingsForm').addEventListener('submit', event => { event.preventDefault(); saveSettingsForm(); });
  $('supportedReasoningEfforts').addEventListener('input', () => syncDefaultEffort());
  $('profileEditor').addEventListener('change', event => {
    const next = event.target.value; event.stopPropagation(); saveSettingsForm();
    if (!$('settingsError').hidden) { $('profileEditor').value = editingProfileId; return; }
    editingProfileId = next; renderProfileLists(); populateProfile();
  });
  $('addProfile').addEventListener('click', () => {
    saveSettingsForm();
    if (!$('settingsError').hidden) return;
    const source = profileDrafts.find(p => p.id === editingProfileId), id = `profile-${crypto.randomUUID()}`;
    profileDrafts.push({ ...structuredClone(source), id, credentialId: id, name: 'New model' });
    editingProfileId = id; renderProfileLists(); populateProfile(); saveSettingsForm();
  });
  $('removeProfile').addEventListener('click', () => {
    if (profileDrafts.length < 2) return;
    profileDrafts = profileDrafts.filter(p => p.id !== editingProfileId);
    editingProfileId = profileDrafts[0].id;
    const fallback = profileDrafts.some(p => p.id === $('defaultProfileId').value) ? $('defaultProfileId').value : editingProfileId;
    renderProfileLists(fallback); populateProfile(); saveSettingsForm();
  });

  // The host confirms a model choice before Send is enabled, so a turn cannot use a stale profile.
  $('modelSelector').addEventListener('change', () => { selectionPending = true; renderRunning(); postChat('modelSelection', { profileId: $('modelSelector').value }); });
  $('effortSelector').addEventListener('change', () => { selectionPending = true; renderRunning(); postChat('modelSelection', { profileId: activeProfile().id, effort: $('effortSelector').value }); });

  // The approval mode can change at any time, including while a turn waits for approval.
  $('chatPermissionMode').addEventListener('change', () => { $('permissionControl').dataset.mode = $('chatPermissionMode').value; postChat('permissionMode', { mode: $('chatPermissionMode').value }); });

  // ----- Host messages -----

  function onState(message) {
    const changedSession = state && state.session.id !== message.session.id;
    const firstMismatch = !state && saved.sessionId && saved.sessionId !== message.session.id;
    if (changedSession) { saveDraft(); finishRename(false); closeToolPicker(); closeAttachMenu(false); }
    const firstState = !state;
    state = message; submitting = false; selectionPending = false;
    if (changedSession || firstMismatch || firstState) { restoreDraft(state.session.id); saveDraft(); }
    if (page !== 'settings' && !settingsDirty) populateSettings(state.settings);
    if (profileDrafts.length) renderKeyStatus();
    for (const name of DISPLAY_PREFERENCES) $('settingsForm').elements.namedItem(name).checked = !!state.settings[name];

    // Configuration problems stay visible until fixed.
    const problems = [...(state.settingsProblems || []), ...(state.permissionDiagnostics ? [`Tools disabled: ${state.permissionDiagnostics}`] : [])];
    $('configProblems').hidden = !problems.length;
    $('configProblems').textContent = problems.join('\n');
    $('bashStatus').textContent = state.bashStatus ? `Status: ${state.bashStatus}` : '';
    $('mcpSecretStatus').textContent = state.mcpSecrets?.length ? `Saved MCP secrets: ${state.mcpSecrets.join(', ')}` : 'No MCP secrets saved';
    renderSession(firstState || changedSession);
    renderServerStatus();
    renderFileChanges();
    approvalCards = state.approvalCards || [];
    renderApprovals(); renderPermissionMode();
    renderHistory(); renderChatActivity();
    renderToolPicker();
  }

  function onMessage(message) {
    switch (message.type) {
      case 'theme': applyTheme(message); break;
      case 'state': onState(message); break;
      case 'turnUpdate': {
        if (!state || state.session.id !== message.sessionId) return;
        const turn = state.session.turns.find(t => t.id === message.turn.id), nodes = turnNodes.get(message.turn.id);
        if (!turn || !nodes) return;
        const follow = nearBottom();
        Object.assign(turn, message.turn); state.session.usage = message.usage;
        renderParts(turn, nodes.parts); nodes.footer.replaceChildren(assistantFooter(turn)); syncTimers(); renderUsage();
        if (toolPicker?.turnId === turn.id) renderToolPicker();
        if (follow) scrollBottom();
        break;
      }
      case 'draft': {
        // The host clears text and images after a send; the chat keeps its tool selection unless the host sets one
        // (a fork sets it, with null for all tools).
        const enabledTools = 'enabledTools' in message ? message.enabledTools : (drafts.get(message.sessionId) ?? newDraft()).enabledTools;
        drafts.set(message.sessionId, { text: message.text || '', images: message.images || [], ...(enabledTools ? { enabledTools } : {}) });
        if (message.sessionId === state?.session.id) { restoreDraft(message.sessionId); submitting = false; renderRunning(); setPage('chat'); }
        saveDraft();
        break;
      }
      case 'activeFile':
        // Replies to an earlier opening of the menu are ignored.
        if (!attachMenu || message.requestId !== attachMenu.requestId) break;
        attachMenu.reference = { text: message.text, name: message.name, unavailable: message.unavailable };
        renderReferenceItem(attachMenu.reference);
        break;
      case 'fileChanges':
        if (state && state.session.id === message.sessionId) { state.fileChanges = message.files; renderFileChanges(); }
        break;
      case 'serverStatus':
        if (state && state.session.id === message.sessionId) { state.serverStatus = message.serverStatus; renderServerStatus(); }
        break;
      case 'approvals':
        // Cards of every chat arrive here; they also drive the Needs approval labels in history.
        approvalCards = message.cards || [];
        if (state) { renderApprovals(); renderHistory(); renderChatActivity(); }
        break;
      case 'chatActivity':
        if (state) { state.sessions = message.sessions; state.anyRunning = message.anyRunning; renderRunning(); renderHistory(); }
        break;
      case 'chatDeleted':
        deletedChats.add(message.sessionId); drafts.delete(message.sessionId); saveDraft();
        break;
      case 'showSettings':
        setPage('settings');
        if (message.focus === 'apiKey') $('apiKey').focus();
        if (message.focus === 'reviewerKey') $('reviewerKey').focus();
        break;
      case 'settingsSaved':
        settingsSaving = false;
        // Only the latest save clears errors; newer invalid edits stay visible.
        if (message.revision === settingsRevision) {
          settingsDirty = false;
          $('settingsError').hidden = true;
          if (noticeSource === 'settings') { $('notice').hidden = true; noticeSource = undefined; }
          renderKeyStatus();
        }
        flushSettings(); renderRunning();
        break;
      case 'settingsSaveFailed':
        settingsSaving = false;
        if (message.revision === settingsRevision) {
          $('settingsError').hidden = false; $('settingsError').textContent = `Settings not saved: ${message.text}`;
          if (page !== 'settings') notice(`Settings not saved: ${message.text}`, true, 'settings');
        }
        flushSettings(); renderRunning();
        break;
      case 'notice':
        if (!message.sessionId || message.sessionId === state?.session.id) {
          submitting = false; selectionPending = false; renderRunning();
          if (state) renderModelSelectors();
          notice(message.text, message.error);
        }
        break;
    }
  }
  webview?.addEventListener('message', event => onMessage(event.data));

  // ----- Edit commands from Visual Studio (Edit menu and shortcuts the IDE handles itself). -----
  window.aigentEdit = (action, text) => {
    const active = document.activeElement;
    const editable = active && (active.tagName === 'TEXTAREA' || (active.tagName === 'INPUT' && /^(text|search|url|password|number)$/.test(active.type)));
    let selected = String(window.getSelection() || '');
    if (editable) {
      try { selected = active.type === 'password' ? '' : active.value.slice(active.selectionStart ?? 0, active.selectionEnd ?? 0); } catch { selected = ''; }
    }
    switch (action) {
      case 'copy': return selected;
      case 'cut': if (editable && selected) document.execCommand('delete'); return selected;
      case 'paste': if (editable && text) document.execCommand('insertText', false, text); return '';
      case 'selectAll':
        if (editable) active.select();
        else { const range = document.createRange(); range.selectNodeContents($(page === 'chat' ? 'messages' : 'settings')); getSelection().removeAllRanges(); getSelection().addRange(range); }
        return '';
      case 'undo': case 'redo': document.execCommand(action); return '';
      case 'focus': if (page === 'chat') $('prompt').focus(); return '';
    }
    return '';
  };

  setHistoryExpanded(historyExpanded);
  setPage('chat');
  post('ready');
})();
