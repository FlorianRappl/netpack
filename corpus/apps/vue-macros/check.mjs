const $ = (selector) => document.querySelector(selector);
const text = (selector) => $(selector)?.textContent.trim();
const enter = (selector, value) => {
  $(selector).value = value;
  $(selector).dispatchEvent(new Event("input"));
};

await until(() => $("#box"));

// Type-only props and events
console.log(text("#defaults"));
console.log(text("#given"));
$("#given").click();
$("#defaults").click();
await until(() => text("#given").includes("<2>"));
console.log(text("#given"), "|", text("#events"));

// Models
console.log($("#model").value, $("#first").value, text("#modifiers"));
enter("#model", "changed");
enter("#first", "Joe");
await until(() => text("#models").endsWith("Joe"));
console.log(text("#models"));

// Style modules
const style = getComputedStyle($("#box"));
console.log(style.color, style.backgroundColor, $("#box").className.replace(/_\w+/g, "_"));

// Custom directives, objects and destructuring in the template
const link = $("#spread");
link.click();
await until(() => text("#events").endsWith("clicked"));
console.log(link.className, link.dataset.x, link.dataset.mark, $("b").title, [...document.querySelectorAll("li")].map((m) => m.textContent).join());

// Compiled in the browser
console.log(text("#runtime").replace(/\s+/g, " "), $("#runtime").dataset.local);
$("#runtime-add").click();
await until(() => text("#runtime-add") === "some");
console.log(text("#runtime-add"));
