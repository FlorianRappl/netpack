// What the configuration of a project gets from "astro/config".
export const defineConfig = (config) => config;
export const getViteConfig = (config) => config;
export const passthroughImageService = () => ({ entrypoint: "passthrough" });
export const sharpImageService = (config = {}) => ({ entrypoint: "sharp", config });
export const envField = new Proxy({}, { get: (_, type) => (options) => ({ type, ...options }) });
export const fontProviders = new Proxy({}, { get: (_, name) => (options) => ({ name, ...options }) });
