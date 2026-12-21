package main

import "container/list"

// Callers serialize access (including hits, which update recency).
// Reuse the tail node at capacity so a miss never clears the whole index.
type recentIndex[T any] struct {
	limit   int
	entries map[string]*list.Element
	order   list.List
}
type recentEntry[T any] struct {
	key   string
	value T
}

func newRecentIndex[T any](limit int) *recentIndex[T] {
	return &recentIndex[T]{limit: limit, entries: make(map[string]*list.Element)}
}
func (r *recentIndex[T]) get(key string) (T, bool) {
	e := r.entries[key]
	if e == nil {
		var zero T
		return zero, false
	}
	r.order.MoveToFront(e)
	return e.Value.(*recentEntry[T]).value, true
}
func (r *recentIndex[T]) remove(key string) {
	if e := r.entries[key]; e != nil {
		delete(r.entries, key)
		r.order.Remove(e)
	}
}
func (r *recentIndex[T]) put(key string, value T) {
	e := r.entries[key]
	if e == nil {
		if len(r.entries) < r.limit {
			r.entries[key] = r.order.PushFront(&recentEntry[T]{key, value})
			return
		}
		e = r.order.Back()
		item := e.Value.(*recentEntry[T])
		delete(r.entries, item.key)
		item.key = key
		r.entries[key] = e
	}
	e.Value.(*recentEntry[T]).value = value
	r.order.MoveToFront(e)
}
