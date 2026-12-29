import { enableMapSet, produce } from "immer";

enableMapSet();
const before = { list: [1], set: new Set(["a"]) };
const after = produce(before, (draft) => {
  draft.list.push(2);
  draft.set.add("b");
});
console.log(before.list.length, after.list.length, [...after.set].join(), Object.isFrozen(after));
