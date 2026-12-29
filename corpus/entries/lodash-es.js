import { chunk, debounce, sortBy } from "lodash-es";

console.log(JSON.stringify(chunk([1, 2, 3, 4], 2)), typeof debounce(() => {}, 100).cancel);
console.log(JSON.stringify(sortBy([{ a: 2 }, { a: 1 }], "a")));
