const text = (selector) => document.querySelector(selector)?.textContent;

await until(() => text("h1"));
console.log(text("h1"), document.querySelector("h1").title, text("ul"), document.querySelector("li").className, text("#total"), text("#none"));
console.log(getComputedStyle(document.querySelector(".home")).color);
document.querySelector("#add").click();
await until(() => text("#some"));
console.log(text("#total"), text("#none"));
document.querySelector("nav a").click();
await until(() => text("#title"));
const input = document.querySelector("input");
input.value = "changed";
input.dispatchEvent(new Event("input"));
await until(() => text("#name") !== "netpack");
console.log(location.pathname, text("#title"), text("#name"));
