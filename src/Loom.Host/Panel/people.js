// The panel's People tab: the user's own list of people, read when the tab is selected
// (GET /tray/people), searched as the user types, added (POST /tray/people), changed (POST /tray/people/{id}) and removed
// (POST /tray/people/{id}/remove). Every reason for a refusal is the daemon's, shown as it comes. "Remove" waits five seconds
// with "Undo" on the row before it is sent; "Undo" sends nothing.
// The page's own words here: the tab's name and line, "Search people", "No one yet.", "Alias", "Name", "Address", "Add",
// "Edit", "Save", "Cancel", "Remove", "Undo" and "loom does not answer.".
'use strict';

(() => {
  // How long a removed person stays on the row with "Undo" before the remove is sent.
  const UNDO_MS = 5_000;
  // The list is read again this long after the last key in the search field.
  const SEARCH_PAUSE_MS = 150;

  const state = {
    // The people last read, in the daemon's order.
    people: [],
    // The person being changed on its row, by id, or null.
    editing: null,
    // The removes waiting for their five seconds, by person id: the timer.
    removing: new Map(),
    // The pause after the last key in the search field, and the number of the last read asked, so that an older answer is
    // not drawn over a newer one.
    pause: null,
    asked: 0,
  };

  const $ = (selector) => document.querySelector(selector);

  // An element with its attributes and children; text is always set as text, never as markup.
  function el(tag, attributes, ...children) {
    const node = document.createElement(tag);
    for (const [name, value] of Object.entries(attributes ?? {})) {
      if (value === null || value === undefined || value === false) continue;
      if (name === 'text') node.textContent = value;
      else if (name.startsWith('on')) node.addEventListener(name.slice(2), value);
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

  function refused(reason) {
    const band = $('#people-refused');
    band.textContent = reason ?? '';
    band.hidden = !reason;
  }

  // ---- Reading ----

  async function load() {
    const mine = ++state.asked;
    const search = $('#people-search').value.trim();
    let response;
    try {
      response = await call('GET', search.length > 0 ? `/tray/people?search=${encodeURIComponent(search)}` : '/tray/people');
    } catch {
      if (mine === state.asked) refused('loom does not answer.');
      return;
    }
    if (mine !== state.asked) return;
    if (response.status === 401) {
      signedOut();
      return;
    }
    if (!response.ok) {
      refused(await reasonOf(response));
      return;
    }
    const people = await response.json();
    if (mine !== state.asked) return;
    state.people = people;
    draw();
  }

  function searched() {
    clearTimeout(state.pause);
    state.pause = setTimeout(load, SEARCH_PAUSE_MS);
  }

  // ---- Drawing ----

  function draw() {
    const rows = state.people.map((person) => row(person));
    $('#people-list').replaceChildren(...rows);
    $('#people-empty').hidden = rows.length > 0;
  }

  // One person: the alias, the name and the address, with "Edit" and "Remove"; while being changed, its three fields with
  // "Save" and "Cancel"; while its remove waits, "Undo" alone.
  function row(person) {
    const item = el('li', { class: 'person', 'data-person': person.id });
    if (state.removing.has(person.id)) {
      item.classList.add('removing');
      item.append(
        el('span', { class: 'alias', text: person.alias }),
        el('span', { class: 'muted', text: ` ${person.name} · ${person.address}` }),
        el('button', { type: 'button', text: 'Undo', onclick: () => undo(person.id) }));
      return item;
    }

    if (state.editing === person.id) {
      const alias = el('input', { type: 'text', value: person.alias, spellcheck: 'false' });
      const name = el('input', { type: 'text', value: person.name, spellcheck: 'false' });
      const address = el('input', { type: 'text', value: person.address, spellcheck: 'false' });
      item.append(
        el('label', null, 'Alias ', alias),
        el('label', null, 'Name ', name),
        el('label', null, 'Address ', address),
        el('button', {
          type: 'button',
          text: 'Save',
          onclick: () => save(person, { alias: alias.value, name: name.value, address: address.value }),
        }),
        el('button', {
          type: 'button',
          text: 'Cancel',
          onclick: () => {
            state.editing = null;
            refused(null);
            draw();
          },
        }));
      return item;
    }

    item.append(
      el('span', { class: 'alias', text: person.alias }),
      el('span', { text: ` ${person.name}` }),
      el('span', { class: 'muted', text: ` ${person.address}` }),
      el('button', {
        type: 'button',
        text: 'Edit',
        onclick: () => {
          state.editing = person.id;
          refused(null);
          draw();
        },
      }),
      el('button', { type: 'button', text: 'Remove', onclick: () => remove(person.id) }));
    return item;
  }

  // ---- Changing ----

  // Sends the fields that changed; refused, the reason shows and the row keeps what was typed.
  async function save(person, typed) {
    const changes = {};
    for (const field of ['alias', 'name', 'address']) {
      if (typed[field] !== person[field]) changes[field] = typed[field];
    }
    if (Object.keys(changes).length > 0) {
      let response;
      try {
        response = await call('POST', `/tray/people/${encodeURIComponent(person.id)}`, changes);
      } catch {
        refused('loom does not answer.');
        return;
      }
      if (response.status === 401) {
        signedOut();
        return;
      }
      if (!response.ok) {
        refused(await reasonOf(response));
        return;
      }
    }
    state.editing = null;
    refused(null);
    await load();
  }

  async function add(event) {
    event.preventDefault();
    const form = $('#people-add');
    const body = {
      alias: form.elements.alias.value,
      name: form.elements.name.value,
      address: form.elements.address.value,
    };
    let response;
    try {
      response = await call('POST', '/tray/people', body);
    } catch {
      refused('loom does not answer.');
      return;
    }
    if (response.status === 401) {
      signedOut();
      return;
    }
    if (!response.ok) {
      refused(await reasonOf(response));
      return;
    }
    form.reset();
    refused(null);
    await load();
  }

  // "Remove" leaves "Undo" on the row for five seconds; only then is the remove sent.
  function remove(id) {
    state.removing.set(id, setTimeout(() => removeNow(id), UNDO_MS));
    if (state.editing === id) state.editing = null;
    draw();
  }

  function undo(id) {
    clearTimeout(state.removing.get(id));
    state.removing.delete(id);
    draw();
  }

  async function removeNow(id) {
    let response;
    try {
      response = await call('POST', `/tray/people/${encodeURIComponent(id)}/remove`);
    } catch {
      state.removing.delete(id);
      refused('loom does not answer.');
      draw();
      return;
    }
    state.removing.delete(id);
    if (response.status === 401) {
      signedOut();
      return;
    }
    if (!response.ok) refused(await reasonOf(response));
    await load();
  }

  // ---- Start ----

  $('#tab-people').addEventListener('loom:selected', load);
  $('#people-search').addEventListener('input', searched);
  $('#people-add').addEventListener('submit', add);
})();
