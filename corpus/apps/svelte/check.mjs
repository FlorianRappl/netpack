const text = (selector) => document.querySelector(selector)?.textContent;
const tasks = () => [...document.querySelectorAll(".task")].map((m) => `${m.textContent}=${m.dataset.status}`).join(" ");

await until(() => text("h1"));
console.log(text("h1"), tasks(), document.querySelector("meta[name=app]").content);
console.log(getComputedStyle(document.querySelector("h1")).color);
document.querySelector(".task").click();
await until(() => text("small") === "1/2");
console.log(tasks());
const input = document.querySelector("input");
input.value = "three";
input.dispatchEvent(new Event("input", { bubbles: true }));
await until(() => input.classList.contains("long"));
document.querySelector("form button").click();
await until(() => text("small") === "2/3");
console.log(tasks(), JSON.stringify(input.value), text("form button"), text("#instances"));
