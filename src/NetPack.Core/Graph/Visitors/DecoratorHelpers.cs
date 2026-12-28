namespace NetPack.Graph.Visitors;

/// <summary>
/// The code that applies decorators. It is a module like any other, so a build only contains
/// it (and of it what is used) if there are decorators, see <see cref="DecoratorLowering"/>.
/// </summary>
internal static class DecoratorHelpers
{
    /// <summary>The name to import it by, which cannot be that of a package.</summary>
    public const string ModuleName = "netpack:decorators";

    public const string Code = """
        const check = (value, name) => {
          if (typeof value !== "function") throw new TypeError(`${name} must be a function.`);
          return value;
        };

        // Calls the decorators, of which the last one comes first.
        const apply = (decorators, value, context, initializers, use) => {
          for (let i = decorators.length - 1; i >= 0; i--) {
            let isDone = false;
            const result = check(decorators[i], "A decorator")(value(), {
              ...context,
              addInitializer(initializer) {
                if (isDone) throw new TypeError("An initializer cannot be added after the decoration.");
                initializers.push(check(initializer, "An initializer"));
              },
            });
            isDone = true;
            if (result !== undefined) use(result);
          }
        };

        export const getKey = key => {
          if (typeof key === "object" || typeof key === "function") {
            key = Reflect.ownKeys({ [key]: 0 })[0];
          }
          return typeof key === "symbol" ? key : `${key}`;
        };

        export const bind = (target, key) => {
          const value = target[key];
          return typeof value === "function" ? (...args) => value.apply(target, args) : value;
        };

        export const begin = target => ({
          original: target,
          target,
          static: [],
          instance: [],
          class: [],
          metadata: Symbol.metadata ? Object.create(Object.getPrototypeOf(target)?.[Symbol.metadata] ?? null) : undefined,
        });

        export const decorate = (state, decorators, kind, name, isStatic, access, original) => {
          const element = { initializers: [], extra: [], descriptor: undefined };
          const isPrivate = !!access;
          const isField = kind === "field";
          const isAccessor = kind === "accessor";
          const owner = isStatic ? state.original : state.original.prototype;
          const key = original ?? name;
          const part = kind === "getter" ? "get" : kind === "setter" ? "set" : "value";
          const descriptor = isField ? undefined : Object.getOwnPropertyDescriptor(owner, key);

          if (original) {
            delete owner[original];
            for (const [part, prefix] of [["value", ""], ["get", "get "], ["set", "set "]]) {
              if (descriptor[part]) Object.defineProperty(descriptor[part], "name", { value: prefix + name, configurable: true });
            }
          }

          if (!access) {
            access = { has: target => name in target };
            if (kind !== "setter") access.get = target => target[name];
            if (isField || isAccessor || kind === "setter") access.set = (target, value) => { target[name] = value; };
          }

          apply(
            decorators,
            () => isField ? undefined : isAccessor ? { get: descriptor.get, set: descriptor.set } : descriptor[part],
            { kind, name, static: isStatic, private: isPrivate, access, metadata: state.metadata },
            isField || isAccessor ? element.extra : isStatic ? state.static : state.instance,
            result => {
              if (isField) {
                element.initializers.unshift(check(result, "The result of a field decorator"));
              } else if (isAccessor) {
                if (typeof result !== "object" || result === null) throw new TypeError("The result of an accessor decorator must be an object.");
                if (result.get !== undefined) descriptor.get = check(result.get, "A getter");
                if (result.set !== undefined) descriptor.set = check(result.set, "A setter");
                if (result.init !== undefined) element.initializers.unshift(check(result.init, "An initializer"));
              } else {
                descriptor[part] = check(result, "The result of a method decorator");
              }
            });

          element.descriptor = descriptor;
          if (!isField && !isPrivate) Object.defineProperty(owner, name, descriptor);
          return element;
        };

        export const finish = (state, name, decorators) => {
          if (decorators) {
            apply(decorators, () => state.target, { kind: "class", name, metadata: state.metadata }, state.class, result => {
              state.target = check(result, "The result of a class decorator");
            });
          }
          if (state.metadata) {
            Object.defineProperty(state.target, Symbol.metadata, { value: state.metadata, enumerable: true, configurable: true, writable: true });
          }
          return state.target;
        };

        export const run = (target, initializers) => {
          for (const initializer of initializers) initializer.call(target);
        };

        export const initialize = (target, element, value) => {
          for (const initializer of element.initializers) value = initializer.call(target, value);
          return value;
        };

        export const decorateLegacy = (decorators, target, key, descriptor) => {
          const isClass = key === undefined;
          const isField = descriptor === undefined;
          let result = isClass ? target : isField ? undefined : (descriptor = Object.getOwnPropertyDescriptor(target, key));
          if (typeof Reflect.decorate === "function") {
            result = isClass ? Reflect.decorate(decorators, target) : Reflect.decorate(decorators, target, key, descriptor);
          } else {
            for (let i = decorators.length - 1; i >= 0; i--) {
              const decorator = decorators[i];
              if (decorator) result = (isClass ? decorator(result) : decorator(target, key, result)) || result;
            }
          }
          if (!isClass && result) Object.defineProperty(target, key, result);
          return result;
        };

        export const decorateParameter = (index, decorator) => (target, key) => decorator(target, key, index);

        // Requires a polyfill such as `reflect-metadata`.
        export const setMetadata = (key, value) => typeof Reflect.metadata === "function" ? Reflect.metadata(key, value) : undefined;

        export const getType = get => {
          try {
            const type = get();
            return typeof type === "function" ? type : Object;
          } catch {
            return Object;
          }
        };
        """;
}
