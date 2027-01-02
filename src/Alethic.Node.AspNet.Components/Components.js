// Places the components of Alethic.Node.AspNet.Components' Component controls on a Web Forms page.
//
// Served once per page through WebResource.axd, before the controls' own scripts, each of which is one call:
//
//     AlethicNodeComponents.place({ id, target, module, source, name, props }, onClientCommand?);
//
// - id: the control's element's id, and the key its command's result comes back under.
// - target: the control's UniqueID, which a command posts back to.
// - module: the URL or specifier of the browser's module to import; absent, the page's global scope is the module.
// - source: how the module is named in messages.
// - name: the path to the component in the module, as its parts.
// - props: the component's props, as JSON, each callback an object whose one key is "$componentCommand".
// - content: the keys of the content of the page in the props, where there is any; each is in the props as an object
//   whose one key is "$componentContent".
// - within: the id of the nearest control whose content this one is in, where it is in any.
// - panel: for a control with content, the UniqueID of the UpdatePanel its commands update, where there is one.
// - onClientCommand: what the control's OnClientCommand evaluates to, where it has one.
//
// The component is handed to the module's outlet, which returns either a function that removes it, or an object with
// remove() and, optionally, update(element, props). A component is known by its control's id, not by its element: when
// the control is placed again, as a partial postback that renders it again does, with the same component from the same
// module, its update is called with the new element and props, and the component lives on; otherwise, or where there is
// no update, it is removed and placed anew. It is removed when its element leaves the page, by a partial postback's new
// markup or by any script, and no element with its id has taken its place.
//
// Content is the page's, in an element of its own. In the props the outlet is given it is an object marked with
// Symbol.for("alethic.node.content"), which no data can have, { element, rendered }: rendered tells whether the server's
// HTML of the component is around it already; where it is not, the content is all the control's element holds. update is
// given the new markup's. The component shows the element where the content goes, best by leaving it where it is. It is
// never lost: where the component takes it off the page while its control is on it, it is put back at the end of the
// control's element. A control with content is placed once the page is parsed, and a control in its content after it,
// whether or not that succeeded, so that an outlet knows the surrounding component by the time it is given one inside.

(function () {
    "use strict";

    if (window.AlethicNodeComponents) {
        return;
    }

    // The placed components, by control id: { element, contents, module, component, remove, update }.
    var placed = new Map();

    function attempt(f) {
        try {
            f();
        } catch (e) {
            console.error(e);
        }
    }

    function remove(id) {
        var placement = placed.get(id);
        placed.delete(id);
        if (placement && placement.remove) {
            attempt(placement.remove);
        }
    }

    // The controls with content whose placing is under way or over, by id: { promise, settle, begun }.
    var surrounding = new Map();

    // The placing of a control with content, which one in its content may wait for before it has begun.
    function placing(id) {
        var entry = surrounding.get(id);
        if (!entry) {
            entry = { begun: false };
            entry.promise = new Promise(function (resolve) {
                entry.settle = resolve;
            });
            surrounding.set(id, entry);
        }

        return entry;
    }

    // Begins placing a control with content, anew where it was placed before.
    function begin(id) {
        if (placing(id).begun) {
            surrounding.delete(id);
        }

        var entry = placing(id);
        entry.begun = true;
        return entry;
    }

    // When the page is parsed.
    function parsed() {
        return document.readyState !== "loading" ? Promise.resolve() : new Promise(function (resolve) {
            document.addEventListener("DOMContentLoaded", function () {
                resolve();
            }, { once: true });
        });
    }

    // What marks content in the props.
    var contentKey = Symbol.for("alethic.node.content");

    // The content of a control, by its key in the props, as its outlet is given it.
    function contentsOf(element, options) {
        var contents = new Map();
        (options.content || []).forEach(function (key) {
            var found = Array.prototype.find.call(element.querySelectorAll("[data-node-content]"), function (i) {
                return i.getAttribute("data-node-content") === options.id + ":" + key;
            });

            var content = { element: found, rendered: found.hasAttribute("data-node-rendered") };
            content[contentKey] = true;
            contents.set(key, content);
        });

        return contents;
    }

    // Puts a control's content back, where its component took it off the page.
    function keep(element, contents) {
        contents.forEach(function (content, key) {
            if (element.isConnected && content.element.isConnected === false) {
                console.error("The component in " + element.id + " left its content '" + key + "' out. It is shown after the component.");
                element.appendChild(content.element);
            }
        });
    }

    // A component whose element has gone is removed, unless an element with its id is on the page in its place: that is
    // a partial postback's new markup, whose script, still to run, places the control again.
    new MutationObserver(function () {
        // First, since what is in the content would otherwise be gone as well.
        placed.forEach(function (placement) {
            keep(placement.element, placement.contents);
        });

        placed.forEach(function (placement, id) {
            if (placement.element.isConnected === false) {
                var next = document.getElementById(id);
                if (next === null || next === placement.element) {
                    remove(id);
                }
            }
        });
    }).observe(document, { childList: true, subtree: true });

    // What an outlet returned, as an object.
    function handle(returned) {
        if (typeof returned === "function") {
            return { remove: returned, update: null };
        }

        if (returned !== null && typeof returned === "object") {
            return {
                remove: typeof returned.remove === "function" ? returned.remove.bind(returned) : null,
                update: typeof returned.update === "function" ? returned.update.bind(returned) : null,
            };
        }

        return { remove: null, update: null };
    }

    // Raises a command: posts back to the control, partially where the page has a ScriptManager, and answers with a
    // promise of the command's result, which the partial postback brings back under the control's id. A full postback
    // replaces the page, and the promise with it.
    function dispatch(options, onClientCommand, name, args) {
        if (onClientCommand && onClientCommand(name, args) === false) {
            return Promise.resolve();
        }

        return new Promise(function (resolve, reject) {
            var manager = window.Sys && Sys.WebForms && Sys.WebForms.PageRequestManager && Sys.WebForms.PageRequestManager.getInstance();
            if (manager) {
                var done = function (sender, e) {
                    manager.remove_endRequest(done);

                    var error = e.get_error();
                    if (error) {
                        e.set_errorHandled(true);
                        reject(error);
                        return;
                    }

                    var item = e.get_dataItems()[options.id];
                    resolve(item === undefined ? undefined : JSON.parse(item));
                };

                manager.add_endRequest(done);
            }

            // Off the component's call stack, as the stock controls' AutoPostBack posts back: the PageRequestManager's
            // __doPostBack reads its callers' arguments, which a strict-mode caller refuses.
            var posted = JSON.stringify({ name: name, args: args });
            setTimeout(function () {
                if (manager && options.content) {
                    // Not registered for partial postbacks, as its content would be with it, so it asks for one.
                    manager.beginAsyncPostBack(options.panel ? [options.panel] : null, options.target, posted);
                } else {
                    __doPostBack(options.target, posted);
                }
            }, 0);
        });
    }

    // Props as the outlet is given them: each command's object a function, named for the command, that raises it, and each
    // content's the content.
    function given(value, options, onClientCommand, contents) {
        if (Array.isArray(value)) {
            return value.map(function (item) {
                return given(item, options, onClientCommand, contents);
            });
        }

        if (value === null || typeof value !== "object") {
            return value;
        }

        var keys = Object.keys(value);
        if (keys.length === 1 && keys[0] === "$componentCommand" && typeof value.$componentCommand === "string") {
            var name = value.$componentCommand;
            var raise = function () {
                return dispatch(options, onClientCommand, name, Array.prototype.slice.call(arguments));
            };

            Object.defineProperty(raise, "name", { value: name });
            return raise;
        }

        if (keys.length === 1 && keys[0] === "$componentContent" && contents.has(value.$componentContent)) {
            return contents.get(value.$componentContent);
        }

        var result = {};
        keys.forEach(function (key) {
            result[key] = given(value[key], options, onClientCommand, contents);
        });

        return result;
    }

    window.AlethicNodeComponents = {

        /**
         * Places a control's component: loads its module, finds the component by name, and hands it to the module's
         * outlet with the control's element and the component's props; or, where the control's component is placed
         * already and can be updated, updates it with them.
         */
        place: function (options, onClientCommand) {
            var loading = options.module ? import(options.module) : Promise.resolve(globalThis);
            var entry = options.content ? begin(options.id) : null;

            var ready = loading;
            if (options.content || options.within) {
                ready = Promise.all([loading, options.content && parsed(), options.within && placing(options.within).promise]).then(function (all) {
                    return all[0];
                });
            }

            var done = ready.then(function (module) {
                var source = options.source || "The page's global scope";

                var component = options.name.reduce(function (at, key) {
                    return at == null ? undefined : at[key];
                }, module);

                if (component == null) {
                    throw new Error(source + " has no " + options.name.join(".") + ".");
                }

                if (typeof module.outlet !== "function") {
                    throw new Error(source + " has no outlet function.");
                }

                var element = document.getElementById(options.id);
                var contents = contentsOf(element, options);
                var props = given(options.props, options, onClientCommand, contents);

                var existing = placed.get(options.id);
                if (existing && existing.update && existing.module === module && existing.component === component) {
                    existing.element = element;
                    existing.contents = contents;
                    attempt(function () {
                        existing.update(element, props);
                    });
                    keep(element, contents);
                    return;
                }

                remove(options.id);

                var placement;
                try {
                    placement = handle(module.outlet(component, element, props));
                } catch (e) {
                    keep(element, contents);
                    throw e;
                }

                placement.element = element;
                placement.contents = contents;
                placement.module = module;
                placement.component = component;
                placed.set(options.id, placement);
            });

            if (entry) {
                done.then(entry.settle, entry.settle);
            }

            return done;
        },

    };
})();
