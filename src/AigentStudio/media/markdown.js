/*
 * Markdown rendering for chat messages, built on the bundled markdown-it (global `markdownit`).
 * Raw HTML is shown as text, links are limited to http, https, and mailto, remote images become links,
 * and tables get a scrollable wrapper. File references become file links (class `file-link`, with the path,
 * line, end line, and column in data attributes); they are only detected here, never resolved.
 * Exposes `window.AigentMarkdown`.
 */
(() => {
  'use strict';

  /** Returns a normalized URL for http, https, or mailto links (with an address); otherwise undefined. */
  function safeLinkUrl(raw) {
    if (typeof raw !== 'string' || raw.length > 10000 || /[\u0000- \u007f]/.test(raw)) return undefined;
    try {
      const url = new URL(raw);
      if (!['https:', 'http:', 'mailto:'].includes(url.protocol)) return undefined;
      if (url.protocol === 'mailto:' && !url.pathname) return undefined;
      return url.toString();
    } catch { return undefined; }
  }

  // ----- File references -----

  /**
   * Parses `path`, `path:line`, `path:line:column`, or `path:line-endLine` by syntax alone. URLs, other schemes,
   * UNC shares, drive-relative paths, and folders are rejected. Without `explicit`, a reference must look like a
   * file: it needs an extension, plus a folder or a line (`@` in front marks any name as a file, as in @Dockerfile).
   */
  function parseFileReference(raw, explicit = false) {
    if (typeof raw !== 'string' || !raw || raw.length > 10000) return undefined;
    let path = raw;
    const marked = !explicit && path.startsWith('@');
    if (marked) path = path.slice(1);

    // An optional location suffix.
    const location = /:(\d+)(?:-(\d+)|:(\d+))?$/.exec(path);
    let line, endLine, column;
    if (location) {
      line = Number(location[1]);
      endLine = location[2] === undefined ? undefined : Number(location[2]);
      column = location[3] === undefined ? undefined : Number(location[3]);
      const valid = value => value === undefined || (value >= 1 && value <= 2147483647);
      if (!valid(line) || !valid(endLine) || !valid(column) || (endLine !== undefined && endLine < line)) return undefined;
      path = path.slice(0, location.index);
    }

    // A drive prefix is the only colon allowed, so a click can never open a URL or another scheme.
    if (!path || path.trim() !== path || /[\u0000-\u001f\u007f<>"|?*]/.test(path) || (!explicit && /[@#]/.test(path))) return undefined;
    const drive = /^[a-z]:[\\/]/i.test(path);
    if ((drive ? path.slice(2) : path).includes(':') || /^[\\/]{2}/.test(path) || /[\\/]$/.test(path)) return undefined;
    const filename = path.split(/[\\/]/).at(-1);
    if (filename === '.' || filename === '..') return undefined;

    // Prose words such as example.com or v1.2.3 are not files unless something marks them as one.
    const hasExtension = /[^.\s]\.[\p{L}\p{N}_-]+$/u.test(filename) || /^\.[\p{L}\p{N}_-]+$/u.test(filename);
    if (!(explicit || marked) && (!hasExtension || (!/[\\/]/.test(path) && line === undefined))) return undefined;
    return { path, line, endLine, column };
  }

  /** Parses inline code as a reference. Bare names need an extension, as in `package.json` or `.gitignore`. */
  function inlineFileReference(raw) {
    if (raw.includes('@') && !raw.startsWith('@') && !/[\\/]/.test(raw)) return undefined;
    const reference = parseFileReference(raw, !raw.startsWith('@'));
    if (!reference) return undefined;
    return raw.startsWith('@') || /[\\/]/.test(reference.path) || /\.[\p{L}\p{N}_-]+$/u.test(reference.path) ? reference : undefined;
  }

  /** Parses a Markdown link destination as a reference; destinations are percent-encoded. */
  function fileLinkDestination(raw) {
    if (typeof raw !== 'string') return undefined;
    try { return parseFileReference(decodeURIComponent(raw), true); } catch { return undefined; }
  }

  /**
   * Finds references in plain text in one pass over bounded tokens: plain paths, @-marked names, quoted paths with
   * spaces (@"my folder/a.cs":30), and backquoted names. Trailing sentence punctuation is not part of a reference.
   */
  function findFileReferences(text) {
    const matches = [];
    const tokens = /@?"[^"\r\n]+"(?::\d+(?:[:-]\d+)?)?|@?'[^'\r\n]+'(?::\d+(?:[:-]\d+)?)?|`[^`\r\n]+`|[^\s<>()[\]{}"'`,;]+/gu;
    for (const match of text.matchAll(tokens)) {
      let raw = match[0], end = match.index + raw.length;
      const quoted = /^@?["'`]/.test(raw);

      // Quotes are removed; the location suffix after the closing quote is kept.
      if (quoted) {
        const offset = raw.startsWith('@') ? 1 : 0, quote = raw[offset];
        const close = raw.lastIndexOf(quote);
        raw = raw.slice(offset + 1, close) + raw.slice(close + 1);
      } else {
        raw = raw.replace(/[.!:]+$/, ''); end = match.index + raw.length;
      }

      const reference = quoted ? inlineFileReference(raw) ?? (match[0].startsWith('@') ? parseFileReference(raw, true) : undefined) : parseFileReference(raw);
      if (reference) matches.push({ start: match.index, end, reference });
    }
    return matches;
  }

  // ----- Markdown -----

  const markdown = window.markdownit({ html: false, breaks: true, linkify: false, typographer: false });
  markdown.validateLink = url => !!safeLinkUrl(url) || !!fileLinkDestination(url);
  const escape = value => markdown.utils.escapeHtml(value);

  /** Returns a file link around already-escaped label HTML. */
  function fileAnchor(reference, label) {
    const location = reference.line === undefined ? '' : `:${reference.line}${reference.endLine !== undefined ? `-${reference.endLine}` : reference.column !== undefined ? `:${reference.column}` : ''}`;
    const data = name => reference[name] === undefined ? '' : ` data-file-${name === 'endLine' ? 'end-line' : name}="${reference[name]}"`;
    return `<a href="#" class="file-link" data-file-path="${escape(reference.path)}"${data('line')}${data('endLine')}${data('column')} title="Open ${escape(reference.path + location)}">${label}</a>`;
  }

  /** Escapes plain text and turns the references in it into file links. */
  function linkText(text) {
    let cursor = 0, html = '';
    for (const match of findFileReferences(text)) {
      html += escape(text.slice(cursor, match.start)) + fileAnchor(match.reference, escape(text.slice(match.start, match.end)));
      cursor = match.end;
    }
    return html + escape(text.slice(cursor));
  }

  // References are detected in text and inline code outside links; fenced code blocks stay plain code.
  markdown.core.ruler.after('inline', 'file_references', state => {
    for (const block of state.tokens) {
      if (block.type !== 'inline' || !block.children) continue;
      let linkDepth = 0;
      for (const token of block.children) {
        if (token.type === 'link_open') linkDepth++;
        if (!linkDepth && token.type === 'text') token.type = 'file_text';
        if (!linkDepth && token.type === 'code_inline') token.meta = { file: inlineFileReference(token.content) };
        if (token.type === 'link_close') linkDepth--;
      }
    }
  });
  markdown.renderer.rules.file_text = (tokens, index) => linkText(tokens[index].content);
  markdown.renderer.rules.code_inline = (tokens, index) => {
    const token = tokens[index], code = `<code>${escape(token.content)}</code>`;
    return token.meta?.file ? fileAnchor(token.meta.file, code) : code;
  };

  // Links never navigate the page; the click handler asks the host to open them. File destinations become file links.
  markdown.renderer.rules.link_open = (tokens, index, options, _env, renderer) => {
    const reference = fileLinkDestination(tokens[index].attrGet('href'));
    if (reference) return fileAnchor(reference, '').replace('</a>', '');
    tokens[index].attrSet('rel', 'noopener noreferrer');
    return renderer.renderToken(tokens, index, options);
  };

  // Table alignment uses classes, because the page allows no inline styles.
  for (const rule of ['th_open', 'td_open']) {
    markdown.renderer.rules[rule] = (tokens, index, options, _env, renderer) => {
      const token = tokens[index];
      const alignment = token.attrGet('style')?.match(/^text-align:(left|center|right)$/)?.[1];
      if (alignment) {
        token.attrs = token.attrs.filter(([name]) => name !== 'style');
        token.attrSet('class', `align-${alignment}`);
      }
      return renderer.renderToken(tokens, index, options);
    };
  }

  // Remote images become links, so nothing is fetched automatically (no tracking pixels).
  markdown.renderer.rules.image = (tokens, index) => {
    const token = tokens[index];
    const url = safeLinkUrl(token.attrGet('src'));
    const label = escape(token.content || 'Image');
    return url ? `<a href="${escape(url)}" rel="noopener noreferrer">${label}</a>` : label;
  };

  // A bounded cache avoids re-parsing unchanged parts on every streamed update.
  const rendered = new Map();
  let cacheSize = 0;
  function render(text) {
    if (rendered.has(text)) {
      const html = rendered.get(text);
      rendered.delete(text); rendered.set(text, html);
      return html;
    }

    const html = markdown.render(text), size = text.length + html.length;
    if (size <= 1000000) {
      while (rendered.size >= 64 || cacheSize + size > 1000000) {
        const [key, value] = rendered.entries().next().value;
        rendered.delete(key); cacheSize -= key.length + value.length;
      }
      rendered.set(text, html); cacheSize += size;
    }
    return html;
  }

  /** Builds an element that shows Markdown as formatted HTML. Only generated markup is inserted; text is escaped. */
  function markdownElement(text) {
    const node = document.createElement('div');
    node.className = 'markdown';
    node.innerHTML = render(text);

    // Wide tables scroll inside their own focusable region.
    for (const table of node.querySelectorAll('table')) {
      const wrapper = document.createElement('div');
      wrapper.className = 'markdown-table'; wrapper.tabIndex = 0;
      wrapper.setAttribute('role', 'region'); wrapper.setAttribute('aria-label', 'Scrollable table');
      table.replaceWith(wrapper); wrapper.append(table);
    }
    return node;
  }

  /**
   * Builds an element that shows text literally (user messages, tool results) with only its file references
   * linked. Explicit Markdown file links such as [label](<path:3>) show their label as the link.
   */
  function fileTextElement(text, tag = 'div', className = '') {
    const node = document.createElement(tag);
    node.className = className;
    const links = /\[((?:\\.|[^\\[\]\r\n])*)\]\(<([^<>\r\n]+)>\)/g;
    let cursor = 0, html = '';
    for (const match of text.matchAll(links)) {
      const reference = fileLinkDestination(match[2]);
      if (!reference) continue;
      html += linkText(text.slice(cursor, match.index));
      const label = match[1].replace(/\\([\\`*_[\]<>&])/g, '$1');
      html += fileAnchor(reference, escape(label));
      cursor = match.index + match[0].length;
    }
    node.innerHTML = html + linkText(text.slice(cursor));
    return node;
  }

  window.AigentMarkdown = { markdownElement, fileTextElement, safeLinkUrl, findFileReferences, parseFileReference, inlineFileReference, fileLinkDestination };
})();
