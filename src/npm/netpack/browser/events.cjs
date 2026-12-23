/**
 * A dependency-free `events` (EventEmitter) implementation for the browser, for use
 * via `--alias events=netpack/browser/events.cjs` or the bundled `node-polyfills`
 * preset. It is a function instead of a class, as many packages still inherit from it by
 * `EventEmitter.call(this)`, or do not even call it at all.
 */

function EventEmitter() {
  if (!Object.prototype.hasOwnProperty.call(this, "_events")) this._events = Object.create(null);
}

function check(listener) {
  if (typeof listener !== "function") throw new TypeError("listener must be a function");
}

function getEvents(emitter) {
  if (!Object.prototype.hasOwnProperty.call(emitter, "_events") || !emitter._events) emitter._events = Object.create(null);
  return emitter._events;
}

function add(emitter, type, listener, prepend) {
  check(listener);
  const events = getEvents(emitter);
  if (events.newListener) emitter.emit("newListener", type, listener.listener || listener);
  const list = events[type] || (events[type] = []);
  if (prepend) list.unshift(listener);
  else list.push(listener);
  return emitter;
}

function wrap(emitter, type, listener) {
  check(listener);
  const wrapped = (...args) => {
    emitter.removeListener(type, wrapped);
    return listener.apply(emitter, args);
  };
  wrapped.listener = listener;
  return wrapped;
}

const methods = {
  setMaxListeners(n) {
    this._maxListeners = n;
    return this;
  },

  getMaxListeners() {
    return this._maxListeners === undefined ? EventEmitter.defaultMaxListeners : this._maxListeners;
  },

  on(type, listener) {
    return add(this, type, listener, false);
  },

  addListener(type, listener) {
    return add(this, type, listener, false);
  },

  prependListener(type, listener) {
    return add(this, type, listener, true);
  },

  once(type, listener) {
    return this.on(type, wrap(this, type, listener));
  },

  prependOnceListener(type, listener) {
    return this.prependListener(type, wrap(this, type, listener));
  },

  removeListener(type, listener) {
    check(listener);
    const events = getEvents(this);
    const list = events[type];
    if (list) {
      // The one that was added last goes first.
      let index = list.length - 1;
      while (index >= 0 && list[index] !== listener && list[index].listener !== listener) index--;
      if (index >= 0) {
        if (list.length === 1) delete events[type];
        else list.splice(index, 1);
        if (events.removeListener) this.emit("removeListener", type, listener.listener || listener);
      }
    }
    return this;
  },

  off(type, listener) {
    return this.removeListener(type, listener);
  },

  removeAllListeners(type) {
    if (type === undefined) this._events = Object.create(null);
    else delete getEvents(this)[type];
    return this;
  },

  listeners(type) {
    return (getEvents(this)[type] || []).map((l) => l.listener || l);
  },

  rawListeners(type) {
    return (getEvents(this)[type] || []).slice();
  },

  listenerCount(type) {
    return (getEvents(this)[type] || []).length;
  },

  eventNames() {
    return Reflect.ownKeys(getEvents(this));
  },

  emit(type, ...args) {
    const list = getEvents(this)[type];
    if (!list) {
      if (type === "error") {
        const error = args[0];
        throw error instanceof Error ? error : new Error("Unhandled error. (" + error + ")");
      }
      return false;
    }
    for (const listener of list.slice()) listener.apply(this, args);
    return true;
  },
};

for (const name of Object.keys(methods)) {
  Object.defineProperty(EventEmitter.prototype, name, { value: methods[name], configurable: true, enumerable: true, writable: true });
}

EventEmitter.prototype._events = undefined;
EventEmitter.prototype._maxListeners = undefined;
EventEmitter.EventEmitter = EventEmitter;
EventEmitter.defaultMaxListeners = 10;
EventEmitter.listenerCount = (emitter, type) => emitter.listenerCount(type);

/** Waits for an event of an emitter or a DOM element. */
EventEmitter.once = (emitter, type) =>
  new Promise((resolve, reject) => {
    if (typeof emitter.addEventListener === "function") {
      emitter.addEventListener(type, (event) => resolve([event]), { once: true });
      return;
    }
    const done = (...args) => {
      emitter.removeListener("error", fail);
      resolve(args);
    };
    const fail = (error) => {
      emitter.removeListener(type, done);
      reject(error);
    };
    emitter.once(type, done);
    if (type !== "error") emitter.once("error", fail);
  });

module.exports = EventEmitter;
