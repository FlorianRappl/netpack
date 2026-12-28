namespace NetPack.Graph.Visitors;

/// <summary>
/// What the code relies on that <see cref="SyntaxLowering"/> creates for classes. It is a
/// module like any other, so a build only contains what is used of it.
/// </summary>
internal static class SyntaxHelpers
{
    /// <summary>The name to import it by, which cannot be that of a package.</summary>
    public const string ModuleName = "netpack:syntax";

    public const string Code = """
        const fail = text => {
          throw new TypeError(text);
        };

        const missing = "Cannot access a private member of an object whose class did not declare it";

        export const getKey = key => {
          if (typeof key === "object" || typeof key === "function") {
            key = Reflect.ownKeys({ [key]: 0 })[0];
          }
          return typeof key === "symbol" ? key : `${key}`;
        };

        export const define = (target, key, value) => {
          if (key in target) Object.defineProperty(target, key, { value, enumerable: true, configurable: true, writable: true });
          else target[key] = value;
        };

        // Methods are part of the class at first, as only there they can use "super".
        export const take = (owner, key, name) => {
          const value = owner[key];
          delete owner[key];
          if (name) Object.defineProperty(value, "name", { value: name, configurable: true });
          return value;
        };

        export const add = (target, store, value) => {
          if (store.has(target)) fail("Cannot initialize the private members of an object twice");
          store.set(target, value);
        };

        export const mark = (target, store) => {
          if (store.has(target)) fail("Cannot initialize the private members of an object twice");
          store.add(target);
        };

        export const get = (target, store) => {
          const value = store.get(target);
          return value !== undefined || store.has(target) ? value : fail(missing);
        };

        export const set = (target, store, value) => {
          if (!store.has(target)) fail(missing);
          store.set(target, value);
          return value;
        };

        export const has = (store, target) =>
          Object(target) === target ? store.has(target) : fail("The right-hand side of \"in\" is not an object");

        export const method = (target, store, value) => store.has(target) ? value : fail(missing);

        export const read = (target, store, getter) =>
          store.has(target) ? getter ? getter.call(target) : fail("The private member has no getter") : fail(missing);

        export const write = (target, store, setter, value) => {
          if (!store.has(target)) fail(missing);
          if (!setter) fail("Cannot assign to a private member without a setter");
          setter.call(target, value);
          return value;
        };

        // The target of an assignment that is not a plain one, e.g. `[this.#a] = list`.
        export const ref = assign => ({ set _(value) { assign(value); } });
        """;
}
