/** @jsx h */
import { h, render } from "./render";
import { version, tags } from "./data.json";
import { shout } from "./legacy.cjs";

enum Level {
  Low = 1,
  High,
}

function List(props: { items: Array<string> }) {
  return <ul>{props.items.map((item) => <li class="item">{item}</li>)}</ul>;
}

console.log(render(<main id="app"><p>{shout("héllo €")}</p><List items={tags} /></main>));
console.log(`version ${version}, level ${Level[Level.High]}`);

import("./lazy").then(({ total }) => console.log(`lazy ${total([1, 2, 3])}`));
