const text = (selector) => document.querySelector(selector)?.textContent;

console.log(text("h1"), text("button"), text("i"), getComputedStyle(document.querySelector("h1")).color);
document.querySelector("button").click();
await until(() => text("button") === "1");
const input = document.querySelector("input");
input.value = "abcdef";
input.dispatchEvent(new Event("input"));
await until(() => text("button") === "11");
console.log(text("i"));
document.querySelector("b").click();
await until(() => text("i") === "0 0");
console.log(JSON.stringify(input.value));
