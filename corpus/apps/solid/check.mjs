const text = (selector) => document.querySelector(selector)?.textContent;
const print = () => console.log(text("h1").trim(), document.querySelector("ul").textContent, document.querySelectorAll(".done").length, text("aside"));

await until(() => text("h1"));
const heading = document.querySelector("h1");
print();
console.log(heading.dataset.mark, getComputedStyle(heading).color, text("#closed"));
document.querySelector("li button").click();
print();
const input = document.querySelector("input");
input.value = "three";
input.dispatchEvent(new Event("input", { bubbles: true }));
document.querySelector("#add").click();
print();
document.querySelector("#more").click();
await until(() => text("#details"));
console.log(text("#details"), text("#closed"), JSON.stringify(input.value), document.querySelector("h1") === heading);
