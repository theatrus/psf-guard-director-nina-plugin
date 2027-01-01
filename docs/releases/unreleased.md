# Unreleased

- Director now follows the **Moonlight limit** of a PSF Guard exposure template. When moonlight costs a filter more exposure time than its limit allows, Director takes other work, and it checks the cost again before each exposure.
- On a rig with a limit, Director takes the filter that moonlight harms most while the sky is dark, and the filter it harms least while the Moon is up. A project's priority still comes first.
- The session explains the choice, for example "Moonlight costs 5.1× for OIII now, over its limit of 3.0×. Taking Ha at 2.8×."
- A cloud hold can end after the Moon has risen. Director allows for the light the Moon adds to the background, for filters with a measured cost.

Limits need a PSF Guard server later than 0.17.
