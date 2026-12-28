const __m = { 0: (module, exports, require) => {
  const a = 99;
  exports.a = a;
}, 1: (module, exports, require) => {
  const { a: a } = require(0);
  exports.default = a;
} };
function __r(id) {
  var factory = __m[id], mod = factory.m;
  if (!mod) {
    mod = factory.m = { exports: {} };
    try {
      factory(mod, mod.exports, __r);
    } catch (err) {
      factory.m = null;
      throw err;
    }
  }
  return mod.exports;
}
const { default: __e0 } = __r(1);
export { __e0 as default };