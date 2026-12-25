(() => {
  if (globalThis.casazenPage) return;

  const clean = text => (text || '').replace(/\s+/g, ' ').trim();
  const key = text => clean(text).replace(/[\s:*]+$/, '').toLocaleLowerCase('it');

  const roots = () => {
    const found = [document];
    for (let at = 0; at < found.length; at++) {
      for (const element of found[at].querySelectorAll('*')) {
        if (element.shadowRoot) found.push(element.shadowRoot);
      }
    }
    return found;
  };
  const all = selector => roots().flatMap(root => [...root.querySelectorAll(selector)]);

  const shown = element => {
    const style = getComputedStyle(element);
    if (style.visibility !== 'visible' || style.display === 'none') return false;
    const box = element.getBoundingClientRect();
    return box.width > 0 && box.height > 0;
  };

  const buttons = 'button, input[type=submit], input[type=button], input[type=reset], input[type=image], [role=button]';
  const boxes = 'input:not([type=hidden]):not([type=submit]):not([type=button]):not([type=reset]):not([type=image]):not([type=checkbox]):not([type=radio]):not([type=file]), textarea, [role=textbox], [contenteditable=true]';
  const roles = {
    button: buttons,
    link: 'a[href], [role=link]',
    textbox: boxes,
    checkbox: 'input[type=checkbox], [role=checkbox]',
    radio: 'input[type=radio], [role=radio]',
    combobox: 'select, [role=combobox]',
    tab: '[role=tab]',
    menuitem: '[role=menuitem]',
    heading: 'h1, h2, h3, h4, h5, h6, [role=heading]',
    table: 'table, [role=table], [role=grid]',
  };

  const roleOf = element => Object.keys(roles).find(role => element.matches(roles[role])) || '';

  const isButton = element => element.matches(buttons);

  // The value of a field is never read here: it can be what the person typed. The value of a button is its label.
  const nameOf = element => {
    const by = element.getAttribute('aria-labelledby');
    if (by) {
      const text = by.split(/\s+/).map(id => element.getRootNode().getElementById?.(id)?.textContent).join(' ');
      if (clean(text)) return clean(text);
    }
    const label = clean(element.getAttribute('aria-label'));
    if (label) return label;
    if (element.labels && element.labels.length) {
      const text = [...element.labels].map(item => {
        const copy = item.cloneNode(true);
        for (const inner of copy.querySelectorAll('input, select, textarea')) inner.remove();
        return copy.textContent;
      }).join(' ');
      if (clean(text)) return clean(text);
    }
    if (element.tagName === 'INPUT' && isButton(element)) return clean(element.value || element.alt || element.title);
    const field = element.matches('input, textarea, select, [contenteditable=true]');
    const inner = field ? '' : clean(element.innerText || element.textContent);
    return inner || clean(element.getAttribute('alt') || element.title || element.getAttribute('placeholder'));
  };

  const refs = new Map();
  let last = 0;
  const keep = element => {
    const id = 'e' + (++last);
    refs.set(id, element);
    return id;
  };

  const byText = wanted => {
    if (!document.body || !key(document.body.innerText).includes(wanted)) return [];
    let element = document.body;
    for (;;) {
      const inner = [...element.children].find(child => shown(child) && key(child.innerText).includes(wanted));
      if (!inner) return [element];
      element = inner;
    }
  };

  const find = locator => {
    const wanted = key(locator.value);
    switch (locator.by) {
      case 'css':
        return all(locator.value).filter(shown);
      case 'label':
        return all('input:not([type=hidden]), select, textarea, [contenteditable=true]').filter(element => shown(element) && key(nameOf(element)) === wanted);
      case 'role':
        return all(roles[locator.value] || `[role="${CSS.escape(locator.value)}"]`)
          .filter(element => shown(element) && (!locator.name || key(nameOf(element)) === key(locator.name)));
      case 'text':
        return wanted ? byText(wanted) : [];
      case 'ref': {
        const element = refs.get(locator.value);
        return element && element.isConnected && shown(element) ? [element] : [];
      }
      default:
        return [];
    }
  };

  const captcha = () => {
    const challenge = /recaptcha\/(api2|enterprise)\/(anchor|bframe)|hcaptcha\.com|challenges\.cloudflare\.com|arkoselabs|funcaptcha|geetest|captcha-delivery\.com/i;
    const known = all('.g-recaptcha, .h-captcha, .cf-turnstile, iframe').some(element => {
      if (element.closest('.grecaptcha-badge') || getComputedStyle(element).display === 'none') return false;
      return element.tagName === 'IFRAME' ? challenge.test(element.src) && !/[?&]size=invisible/.test(element.src) : element.dataset.size !== 'invisible';
    });
    return known || all('img, input').some(element => shown(element)
      && [element.id, element.getAttribute('name'), element.getAttribute('alt'), element.tagName === 'IMG' ? element.getAttribute('src') : ''].some(text => /captcha/i.test(text || '')));
  };

  const changed = element => {
    element.dispatchEvent(new Event('input', { bubbles: true }));
    element.dispatchEvent(new Event('change', { bubbles: true }));
  };

  globalThis.casazenPage = {
    element: id => refs.get(id) || null,

    locate(locators) {
      for (const locator of locators) {
        const found = find(locator);
        if (found.length) return { count: found.length, id: keep(found[0]) };
      }
      return { count: 0 };
    },

    look(expectations) {
      const matched = [];
      for (const expectation of expectations) {
        if (expectation.any.some(locator => find(locator).length)) matched.push(expectation.name);
      }
      return { matched, captcha: captcha() };
    },

    field(id) {
      const element = refs.get(id);
      return element ? { tag: element.tagName, type: (element.type || '').toLowerCase(), locked: !!(element.disabled || element.readOnly) } : null;
    },

    // Something else can lie over the element, as a notice about cookies: the click would land there.
    reachable(id) {
      const element = refs.get(id);
      const box = element.getClientRects()[0];
      if (!box) return false;
      const top = element.getRootNode().elementFromPoint(box.left + box.width / 2, box.top + box.height / 2);
      return !!top && (element.contains(top) || top.contains(element) || [...(element.labels || [])].some(label => label.contains(top)));
    },

    // Typing starts from an empty field, and from the page's own setter: a framework that watches the field sees both changes.
    empty(id) {
      const element = refs.get(id);
      element.focus();
      if (typeof element.select === 'function') element.select();
      return true;
    },

    typed: (id, length) => (refs.get(id)?.value ?? '').length === length,

    assign(id, value) {
      const element = refs.get(id);
      const setter = Object.getOwnPropertyDescriptor(Object.getPrototypeOf(element), 'value')?.set;
      if (setter) setter.call(element, value); else element.value = value;
      changed(element);
      return element.value === value;
    },

    choose(id, value) {
      const element = refs.get(id);
      const wanted = key(value);
      const option = [...(element.options || [])].filter(item => key(item.label) === wanted || item.value === value);
      if (option.length !== 1) return false;
      element.value = option[0].value;
      changed(element);
      return true;
    },

    checked: id => !!refs.get(id)?.checked,

    text(id) {
      return clean(refs.get(id)?.innerText).slice(0, 4000);
    },

    rows(id) {
      const element = refs.get(id);
      const lines = element.tagName === 'TABLE' ? [...element.rows] : [...element.querySelectorAll('tr, [role=row]')];
      return lines.filter(shown).slice(0, 1000).map(line =>
        [...line.querySelectorAll('th, td, [role=cell], [role=gridcell], [role=columnheader], [role=rowheader]')].slice(0, 40).map(cell => clean(cell.innerText).slice(0, 500)));
    },

    outline() {
      const items = [];
      for (const element of all(`${buttons}, ${boxes}, a[href], [role=link], select, [role=combobox], input[type=checkbox], input[type=radio], [role=tab], [role=menuitem], table`)) {
        if (items.length === 150) break;
        if (!shown(element)) continue;
        items.push({ ref: keep(element), role: roleOf(element), name: element.tagName === 'TABLE' ? clean(element.caption?.innerText) : nameOf(element).slice(0, 120), type: element.tagName === 'INPUT' ? element.type : null });
      }
      return { title: clean(document.title).slice(0, 200), text: clean(document.body?.innerText).slice(0, 4000), items };
    },

    storage() {
      const read = area => {
        try { return Object.fromEntries(Object.entries(area)); } catch { return {}; }
      };
      return { origin: location.origin, local: read(localStorage), session: read(sessionStorage) };
    },
  };
})();
