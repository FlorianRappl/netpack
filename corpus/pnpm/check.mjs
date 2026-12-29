const text = (selector) => document.querySelector(selector)?.textContent;

await until(() => text("table"));
console.log(text("table"), document.querySelector("input").placeholder);
document.querySelector("#add").click();
await until(() => text("[role=alert]"));
console.log(text("table"), text("[role=alert]"));
