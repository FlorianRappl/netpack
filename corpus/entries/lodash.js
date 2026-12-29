import _ from "lodash";
import chunk from "lodash/chunk";

console.log(JSON.stringify(_.groupBy([1, 2, 3], (n) => n % 2)));
console.log(_.template("Hello <%= name %>!")({ name: "netpack" }), JSON.stringify(chunk([1, 2, 3], 2)));
