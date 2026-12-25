// The same as `querystring.cjs`, for those who prefer an ES module.
import querystring from "./querystring.cjs";

export const { parse, stringify, escape, unescape } = querystring;
export default querystring;
