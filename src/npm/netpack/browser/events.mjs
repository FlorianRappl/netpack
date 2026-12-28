// The same as `events.cjs`, for those who prefer an ES module.
import EventEmitter from "./events.cjs";

export const { once } = EventEmitter;
export { EventEmitter };
export default EventEmitter;
