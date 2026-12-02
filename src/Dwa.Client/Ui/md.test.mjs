import { test } from 'node:test';
import assert from 'node:assert/strict';

class Node_ {
  constructor() {
    this.childNodes = [];
  }
  appendChild(child) {
    if (child.nodeType === 11) {
      this.childNodes.push(...child.childNodes);
      child.childNodes = [];
    } else {
      this.childNodes.push(child);
    }
    return child;
  }
  append(...items) {
    for (const item of items) this.appendChild(typeof item === 'string' ? new Text(item) : item);
  }
  get children() {
    return this.childNodes.filter((n) => n.nodeType === 1);
  }
  get textContent() {
    return this.childNodes.map((n) => n.textContent).join('');
  }
}

class Text extends Node_ {
  constructor(data) {
    super();
    this.nodeType = 3;
    this.data = data;
  }
  get textContent() {
    return this.data;
  }
}

class Element extends Node_ {
  constructor(tag) {
    super();
    this.nodeType = 1;
    this.tagName = tag.toUpperCase();
    this.attrs = {};
  }
  setAttribute(name, value) {
    this.attrs[name] = String(value);
  }
  getAttribute(name) {
    return this.attrs[name] ?? null;
  }
}

class Fragment extends Node_ {
  constructor() {
    super();
    this.nodeType = 11;
  }
}

globalThis.document = {
  createElement: (tag) => new Element(tag),
  createTextNode: (data) => new Text(data),
  createDocumentFragment: () => new Fragment(),
};

const { render } = await import('./wwwroot/md.js');

const all = (node, tag) =>
  node.childNodes.flatMap((n) => (n.nodeType === 1 ? [...(n.tagName === tag.toUpperCase() ? [n] : []), ...all(n, tag)] : []));

test('script_tag_renders_as_text', () => {
  const input = '<script>alert(1)</script> and <img src=x onerror=alert(1)>';
  const frag = render(input);
  assert.equal(all(frag, 'script').length, 0);
  assert.equal(all(frag, 'img').length, 0);
  assert.equal(frag.textContent, input);
});

test('javascript_link_not_linked', () => {
  const frag = render('[click](javascript:alert(1)) and [x](JaVaScRiPt:alert(2)) and [d](data:text/html,hi)');
  assert.equal(all(frag, 'a').length, 0);
  assert.match(frag.textContent, /javascript:alert\(1\)/);
});

test('https_links_shown_with_url', () => {
  const frag = render('see [docs](https://example.com/a?b=1) or https://example.org/x.');
  const links = all(frag, 'a');
  assert.deepEqual(links.map((a) => a.getAttribute('href')), ['https://example.com/a?b=1', 'https://example.org/x']);
  assert.equal(links[0].textContent, 'docs (https://example.com/a?b=1)');
  assert.equal(links[0].getAttribute('rel'), 'noopener noreferrer');
  assert.equal(frag.textContent.endsWith('.'), true);
});

test('bold_and_code', () => {
  const frag = render('**bold** *it* and `<b>code</b>`');
  assert.equal(all(frag, 'strong')[0].textContent, 'bold');
  assert.equal(all(frag, 'em')[0].textContent, 'it');
  const code = all(frag, 'code')[0];
  assert.equal(code.textContent, '<b>code</b>');
  assert.equal(all(frag, 'b').length, 0);
});

test('fenced_code_preserves_text', () => {
  const frag = render('before\n```js\n<b>x</b>\n  **y** `z`\n```\nafter');
  const pre = all(frag, 'pre')[0];
  assert.equal(pre.textContent, '<b>x</b>\n  **y** `z`');
  assert.equal(all(pre, 'strong').length, 0);
  assert.match(frag.textContent, /before/);
  assert.match(frag.textContent, /after/);
});

test('lists', () => {
  const frag = render('- one\n- two\n\n1. a\n2. b');
  assert.equal(all(frag, 'ul')[0].children.length, 2);
  assert.equal(all(frag, 'ol')[0].children.length, 2);
  assert.equal(all(frag, 'li')[0].textContent, 'one');
});

test('unterminated_fence_still_text', () => {
  const frag = render('```\nopen <i>');
  assert.equal(all(frag, 'pre')[0].textContent, 'open <i>');
});
