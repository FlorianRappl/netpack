import { createApp } from "vue";
import App from "./App.vue";

createApp(App)
  .directive("upper", {
    mounted(el, { arg, modifiers }) {
      el.title = `${el.textContent.toUpperCase()} ${arg} ${Object.keys(modifiers)}`;
    },
  })
  .mount("#app");
