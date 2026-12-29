const text = (selector) => document.querySelector(selector)?.textContent;

await until(() => text("h1"));
console.log(text("h1"), text("#count"), text("header"));
document.querySelector("#count").click();
await until(() => text("#count") === "Count: 1");
console.log(text("#count"), getComputedStyle(document.querySelector("#count")).backgroundColor);
document.querySelector("header a").click();
await until(() => text("#title") && text("[role=dialog]"));
console.log(location.pathname, text("#title"), text("[role=dialog]"), document.querySelector("input").value);
console.log(getComputedStyle(document.querySelector("#title")).color);
