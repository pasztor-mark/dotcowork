const INLINE = new RegExp(
  [
    '`([^`\\n]+)`',
    '\\*\\*(\\S(?:[^*\\n]*?\\S)?)\\*\\*',
    '\\*(\\S(?:[^*\\n]*\\S)?)\\*',
    '\\[([^\\]\\n]+)\\]\\((https?:\\/\\/[^\\s)]+)\\)',
    '(https?:\\/\\/[^\\s<>]+)',
  ].join('|'),
  'gi',
);

function safeUrl(url) {
  try {
    const protocol = new URL(url).protocol;
    return protocol === 'http:' || protocol === 'https:' ? url : null;
  } catch {
    return null;
  }
}

function el(tag, text) {
  const node = document.createElement(tag);
  if (text !== undefined) node.appendChild(document.createTextNode(text));
  return node;
}

function link(url, label) {
  const a = el('a', label);
  a.setAttribute('href', url);
  a.setAttribute('rel', 'noopener noreferrer');
  a.setAttribute('target', '_blank');
  return a;
}

function inline(text, parent) {
  let last = 0;
  const plain = (s) => {
    if (s) parent.appendChild(document.createTextNode(s));
  };
  for (const m of text.matchAll(INLINE)) {
    plain(text.slice(last, m.index));
    last = m.index + m[0].length;
    if (m[1] !== undefined) parent.appendChild(el('code', m[1]));
    else if (m[2] !== undefined) parent.appendChild(el('strong', m[2]));
    else if (m[3] !== undefined) parent.appendChild(el('em', m[3]));
    else if (m[4] !== undefined) {
      if (safeUrl(m[5])) parent.appendChild(link(m[5], `${m[4]} (${m[5]})`));
      else plain(m[0]);
    } else {
      const url = m[6].replace(/[.,;:!?)\]'"]+$/, '');
      if (safeUrl(url)) {
        parent.appendChild(link(url, url));
        plain(m[6].slice(url.length));
      } else plain(m[0]);
    }
  }
  plain(text.slice(last));
}

export function render(text) {
  const frag = document.createDocumentFragment();
  const lines = String(text ?? '').replace(/\r\n?/g, '\n').split('\n');
  let para = [];
  const flush = () => {
    if (!para.length) return;
    const p = document.createElement('p');
    inline(para.join('\n'), p);
    frag.appendChild(p);
    para = [];
  };
  for (let i = 0; i < lines.length; ) {
    const line = lines[i];
    if (/^```/.test(line)) {
      flush();
      const body = [];
      for (i++; i < lines.length && !/^```\s*$/.test(lines[i]); i++) body.push(lines[i]);
      i++;
      const pre = document.createElement('pre');
      pre.appendChild(el('code', body.join('\n')));
      frag.appendChild(pre);
      continue;
    }
    const bullet = /^\s*-\s+(.*)$/.exec(line);
    const numbered = /^\s*\d+\.\s+(.*)$/.exec(line);
    if (bullet || numbered) {
      flush();
      const pattern = bullet ? /^\s*-\s+(.*)$/ : /^\s*\d+\.\s+(.*)$/;
      const list = document.createElement(bullet ? 'ul' : 'ol');
      for (let m; i < lines.length && (m = pattern.exec(lines[i])); i++) {
        const li = document.createElement('li');
        inline(m[1], li);
        list.appendChild(li);
      }
      frag.appendChild(list);
      continue;
    }
    if (line.trim() === '') flush();
    else para.push(line);
    i++;
  }
  flush();
  return frag;
}
