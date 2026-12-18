// The panel's Settings, read each time its button at the top opens it (the button and the tabs are panel.js's). It renders
// what the daemon sends (GET /tray/settings): every label, help line, source, "applies" mark and choice is the daemon's.
// It sends the values the user changed (PUT /tray/settings) and shows the daemon's reasons beside their fields;
// "Reset to default" sends the setting cleared, which deletes what is saved for it; "Restart loom" asks
// the daemon to restart (POST /tray/restart) and reads it again once a new run of it answers. Where the settings come from,
// and the hand edits to loom.json not used, are the daemon's lines, shown as they come.
// The page's own words here: "Save", "Saved.", "Nothing to save.", "Not saved", "Reset to default", the restart line and
// button, and what the page says while loom restarts.
'use strict';

(() => {
  // While loom restarts, the page asks every two seconds, and gives up after two minutes.
  const RETRY_MS = 2_000;
  const GIVE_UP_MS = 120_000;

  const state = {
    // The settings last drawn: the text each field showed, by key, to send only what changed.
    shown: new Map(),
    // The run of the daemon the page last read (SettingsPage.instance).
    instance: null,
    restarting: false,
  };

  const $ = (selector) => document.querySelector(selector);

  // An element with its attributes and children; text is always set as text, never as markup.
  function el(tag, attributes, ...children) {
    const node = document.createElement(tag);
    for (const [name, value] of Object.entries(attributes ?? {})) {
      if (value === null || value === undefined || value === false) continue;
      if (name === 'text') node.textContent = value;
      else node.setAttribute(name, value === true ? '' : String(value));
    }
    for (const child of children) {
      if (child !== null && child !== undefined) node.append(child);
    }
    return node;
  }

  function call(method, path, body) {
    const init = { method, credentials: 'same-origin', cache: 'no-store', headers: {} };
    if (body !== undefined) {
      init.headers['Content-Type'] = 'application/json';
      init.body = JSON.stringify(body);
    }
    return fetch(path, init);
  }

  // The reason the daemon gave for a refusal (a problem's detail), else its status.
  async function reasonOf(response) {
    try {
      const problem = await response.json();
      if (problem && typeof problem.detail === 'string' && problem.detail.length > 0) return problem.detail;
    } catch {
      // Not a problem document: the status says it.
    }
    return `loom answered ${response.status}.`;
  }

  // Signed out meanwhile: the page starts again, on the token field.
  function signedOut() {
    window.location.reload();
  }

  function status(text) {
    $('#settings-status').textContent = text;
  }

  // ---- Reading ----

  // Each opening of the tab reads again; an earlier read answering after a later one must not draw over it.
  let latestLoad = 0;

  async function load() {
    const mine = ++latestLoad;
    let response;
    try {
      response = await call('GET', '/tray/settings');
    } catch {
      if (mine === latestLoad) status('loom does not answer.');
      return;
    }
    if (mine !== latestLoad) return;
    if (response.status === 401) {
      signedOut();
      return;
    }
    if (!response.ok) {
      status(await reasonOf(response));
      return;
    }
    const page = await response.json();
    if (mine === latestLoad) draw(page);
  }

  // ---- Drawing ----

  // A list is shown as one line, its items separated by commas; nothing set is an empty field.
  function asText(value) {
    if (value === null || value === undefined) return '';
    return Array.isArray(value) ? value.join(', ') : String(value);
  }

  // A line of the daemon's at the head of the tab, hidden when the daemon gives none.
  function line(selector, text) {
    const band = $(selector);
    band.hidden = !text;
    band.textContent = text ?? '';
  }

  function draw(page) {
    state.instance = page.instance;
    state.shown.clear();
    line('#settings-source', page.sourceNotice);
    line('#settings-hand-edits', page.handEdits);
    const problem = $('#settings-problem');
    problem.hidden = !page.problem;
    problem.replaceChildren(page.problem ? page.problem : '');
    $('#settings-refused').hidden = true;
    $('#settings-form .fields').replaceChildren(...page.settings.map(field));
    $('#restart').hidden = !page.restartNeeded;
  }

  // One setting: its label and field, the chosen choice's detail, its help, where its value comes from and when a change
  // applies; when loom.json holds a value not yet in use, what is saved and what is in use until loom restarts. The field
  // shows what loom.json holds, so that a save keeps it. A setting that does not apply with the settings in use is greyed and
  // not offered, with the daemon's reason.
  function field(setting, index) {
    const id = `setting-${index}`;
    const text = asText(setting.pending ? setting.saved : setting.value);
    const box = el('div', { class: setting.inactive ? 'setting inactive' : 'setting', 'data-key': setting.key });
    box.append(el('label', { for: id, text: setting.label }));

    let input;
    let detail = null;
    if (setting.kind === 'choice') {
      input = el('select', { id, disabled: setting.readOnly || setting.inactive });
      for (const choice of setting.choices ?? []) {
        input.append(el('option', { value: choice.value, text: choice.label }));
      }
      input.value = text;
      detail = el('p', { class: 'detail muted' });
      const showDetail = () => {
        const chosen = (setting.choices ?? []).find((c) => c.value === input.value);
        detail.textContent = chosen?.detail ?? '';
        detail.hidden = !chosen?.detail;
      };
      input.addEventListener('change', showDetail);
      showDetail();
    } else {
      input = el('input', {
        id,
        type: 'text',
        spellcheck: 'false',
        inputmode: setting.kind === 'number' ? 'numeric' : null,
        placeholder: setting.placeholder,
        disabled: setting.readOnly || setting.inactive,
      });
      input.value = text;
    }
    input.dataset.kind = setting.kind;
    // What the field shows now, a choice the select could not show included, so that only a change is sent.
    state.shown.set(setting.key, input.value);
    box.append(input);
    if (detail) box.append(detail);
    if (setting.inactiveLabel) box.append(el('p', { class: 'inactive-reason muted', text: setting.inactiveLabel }));
    box.append(el('p', { class: 'help muted', text: setting.help }));
    box.append(el('p', { class: 'marks muted', text: `${setting.sourceLabel} · ${setting.appliesLabel}` }));
    if (setting.pendingLabel) box.append(el('p', { class: 'pending', text: setting.pendingLabel }));
    if (setting.resettable) {
      const reset = el('button', { type: 'button', class: 'reset', text: 'Reset to default' });
      reset.addEventListener('click', () => resetToDefault(setting.key));
      box.append(reset);
    }
    return box;
  }

  // ---- Saving ----

  // The values changed since the settings were drawn: a list as its items, an empty field as empty (the daemon clears it).
  function changes() {
    const values = {};
    for (const box of document.querySelectorAll('#settings .setting')) {
      const input = box.querySelector('input, select');
      if (input.disabled) continue;
      const key = box.dataset.key;
      if (input.value === state.shown.get(key)) continue;
      values[key] = input.dataset.kind === 'list'
        ? input.value.split(',').map((item) => item.trim()).filter((item) => item.length > 0)
        : input.value;
    }
    return values;
  }

  // Each reason beside its field; one about loom.json as a whole under the fields. The fields keep what was typed.
  function refused(reasons) {
    for (const old of document.querySelectorAll('#settings .setting .refused')) old.remove();
    const general = [];
    for (const { key, reason } of reasons) {
      const box = key === null ? null : document.querySelector(`#settings .setting[data-key="${CSS.escape(key)}"]`);
      const band = el('p', { class: 'refused', role: 'alert' }, el('strong', { text: '⚠ Not saved: ' }), reason);
      if (box) box.append(band);
      else general.push(reason);
    }
    const bottom = $('#settings-refused');
    bottom.replaceChildren(el('strong', { text: '⚠ Not saved: ' }), general.join(' '));
    bottom.hidden = general.length === 0;
  }

  async function save(event) {
    event.preventDefault();
    const values = changes();
    if (Object.keys(values).length === 0) {
      status('Nothing to save.');
      return;
    }

    await send(values, 'Saved.');
  }

  // One setting cleared: the daemon deletes what is saved for it, and its default applies.
  function resetToDefault(key) {
    return send({ [key]: null }, 'Reset to default.');
  }

  async function send(values, done) {
    status('');
    let response;
    try {
      response = await call('PUT', '/tray/settings', { values });
    } catch {
      status('loom does not answer; nothing was saved.');
      return;
    }
    if (response.status === 401) {
      signedOut();
      return;
    }
    if (response.status === 400) {
      const body = await response.json();
      refused(body.reasons ?? []);
      return;
    }
    if (!response.ok) {
      status(await reasonOf(response));
      return;
    }
    draw(await response.json());
    status(done);
    // The panel's script reads again what it takes from the settings, the folder view's start.
    document.dispatchEvent(new CustomEvent('loom:settings-saved'));
  }

  // ---- Restart ----

  // The daemon stops after answering; the tray (Windows) or the service manager starts it again. The page asks until a new
  // run of the daemon answers, then draws what it says.
  async function restart() {
    if (state.restarting) return;
    const button = $('#restart-loom');
    let response;
    try {
      response = await call('POST', '/tray/restart');
    } catch {
      status('loom does not answer.');
      return;
    }
    if (response.status === 401) {
      signedOut();
      return;
    }
    if (!response.ok) {
      status(`Not restarted: ${await reasonOf(response)}`);
      return;
    }

    state.restarting = true;
    button.disabled = true;
    status('Restarting loom…');
    const before = state.instance;
    const since = Date.now();
    const again = async () => {
      try {
        const answer = await call('GET', '/tray/settings');
        if (answer.ok) {
          const page = await answer.json();
          if (page.instance !== before) {
            state.restarting = false;
            button.disabled = false;
            draw(page);
            status('loom restarted.');
            return;
          }
        }
      } catch {
        // Not answering yet.
      }
      if (Date.now() - since >= GIVE_UP_MS) {
        state.restarting = false;
        button.disabled = false;
        status("loom has not come back. On Windows, use Start loom in the tray's menu; elsewhere, start it again.");
        return;
      }
      setTimeout(again, RETRY_MS);
    };
    setTimeout(again, RETRY_MS);
  }

  // ---- Start ----

  $('#open-settings').addEventListener('loom:selected', load);
  $('#settings-form').addEventListener('submit', save);
  $('#restart-loom').addEventListener('click', restart);
})();
